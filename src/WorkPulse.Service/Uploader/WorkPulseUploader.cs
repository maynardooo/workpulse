using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using WorkPulse.Service.Configuration;

namespace WorkPulse.Service.Uploader;

public enum UploadCycleOutcome
{
    Disabled,
    NotConfigured,
    NoNewLines,
    Uploaded,
    BackedOff,
    AuthProblem,
}

public sealed record UploadCycleResult(UploadCycleOutcome Outcome, TimeSpan NextDelay, int LinesSent, string? Detail);

/// <summary>
/// Mesin uploader: membaca baris JSONL baru dari folder data dan mendorongnya
/// ke server lewat POST /ingest. Tidak pernah menulis/menghapus JSONL lokal.
/// At-least-once + dedupe server: kirim ulang batch yang sama aman.
/// </summary>
public sealed class WorkPulseUploader
{
    private const int BaseBackoffSeconds = 5;
    private const double JitterFraction = 0.25;

    /// <summary>
    /// Fragmen akhir berkas yang tidak berubah selama ini dianggap robek
    /// (tulisan terpotong crash) dan dilewati, supaya sweep tidak macet.
    /// </summary>
    private static readonly TimeSpan StalePartialThreshold = TimeSpan.FromMinutes(5);

    private readonly UploaderOptions _options;
    private readonly string _dataDirectory;
    private readonly ITokenStore _tokenStore;
    private readonly HttpClient _httpClient;
    private readonly UploadCursorStore _cursorStore;
    private readonly JsonlTailReader _reader;
    private readonly ILogger<WorkPulseUploader> _logger;
    private int _consecutiveFailures;

    private static readonly JsonSerializerOptions ResponseJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    public WorkPulseUploader(
        UploaderOptions options,
        string dataDirectory,
        ITokenStore tokenStore,
        HttpClient httpClient,
        UploadCursorStore cursorStore,
        JsonlTailReader reader,
        ILogger<WorkPulseUploader> logger)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _dataDirectory = dataDirectory ?? throw new ArgumentNullException(nameof(dataDirectory));
        _tokenStore = tokenStore ?? throw new ArgumentNullException(nameof(tokenStore));
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _cursorStore = cursorStore ?? throw new ArgumentNullException(nameof(cursorStore));
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>True setelah server menjawab 401 (token bermasalah).</summary>
    public bool AuthProblem { get; private set; }

    /// <summary>Satu siklus upload: sapu semua tanggal sampai hari ini.</summary>
    public async Task<UploadCycleResult> UploadOnceAsync(CancellationToken cancellationToken = default)
    {
        if (!_options.Enabled)
        {
            return new UploadCycleResult(UploadCycleOutcome.Disabled, Cadence(), 0, "Uploader nonaktif.");
        }

        if (!Uri.TryCreate(_options.ServerBaseUrl, UriKind.Absolute, out var baseUri)
            || string.IsNullOrWhiteSpace(_options.ClientId))
        {
            return new UploadCycleResult(UploadCycleOutcome.NotConfigured, Cadence(), 0,
                "ServerBaseUrl / ClientId belum dikonfigurasi.");
        }

        string? token;
        try
        {
            token = _tokenStore.ReadToken();
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or IOException or UnauthorizedAccessException)
        {
            AuthProblem = true;
            _logger.LogError(ex, "Berkas token tidak bisa dibaca/dibuka.");
            return new UploadCycleResult(UploadCycleOutcome.AuthProblem, NextBackoff(), 0,
                "Berkas token tidak bisa dibaca.");
        }

        if (string.IsNullOrWhiteSpace(token))
        {
            return new UploadCycleResult(UploadCycleOutcome.NotConfigured, Cadence(), 0,
                "Token belum ada (client belum terdaftar).");
        }

        var today = DateOnly.FromDateTime(DateTime.Now);
        var cursor = _cursorStore.Load() ?? UploadCursor.Empty();

        var totalSent = 0;
        var dates = ListDataDates(today);
        foreach (var date in dates)
        {
            var (nextCursor, sent, outcome) = await UploadDateAsync(
                baseUri, token, date, cursor.ForDate(date), cancellationToken).ConfigureAwait(false);
            cursor = cursor.WithDate(date, nextCursor);
            totalSent += sent;
            if (outcome is not null)
            {
                // Gagal di tengah sapu: simpan cursor apa adanya, backoff.
                _cursorStore.Save(cursor);
                return outcome;
            }
        }

        _cursorStore.Save(cursor.PruneTo(dates));
        if (totalSent > 0)
        {
            _consecutiveFailures = 0;
            return new UploadCycleResult(UploadCycleOutcome.Uploaded, Cadence(), totalSent, null);
        }

        return new UploadCycleResult(UploadCycleOutcome.NoNewLines, Cadence(), 0, null);
    }

    private async Task<(DateCursor NextCursor, int Sent, UploadCycleResult? Failure)> UploadDateAsync(
        Uri baseUri, string token, DateOnly date, DateCursor dateCursor, CancellationToken cancellationToken)
    {
        var path = Path.Combine(_dataDirectory, $"activity_{date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}.jsonl");
        var offset = dateCursor.OffsetBytes;
        var lastKey = dateCursor.LastLineKey;
        var sent = 0;

        // Validasi cursor sekali saat mulai dari offset tersimpan.
        if (offset > 0 && lastKey is not null && !_reader.ValidateCursor(path, offset, lastKey))
        {
            _logger.LogWarning("Cursor {Date} offset {Offset} tidak valid; baca ulang dari awal.", date, offset);
            offset = 0;
            lastKey = null;
        }

        while (true)
        {
            var (lines, newOffset, newLastKey, needsReset, partialBytesHeld) =
                _reader.ReadNewLines(path, offset);
            if (needsReset)
            {
                offset = 0;
                lastKey = null;
                continue;
            }

            // Pisahkan baris korup (bukan JSON valid): tidak bisa dikirim,
            // lewati saja supaya antrean tidak macet.
            var sendable = new List<TailLine>(lines.Count);
            var corruptBytes = 0L;
            foreach (var line in lines)
            {
                if (line.Key is null)
                {
                    corruptBytes += line.ByteLengthIncludingNewline;
                }
                else
                {
                    sendable.Add(line);
                }
            }

            if (corruptBytes > 0)
            {
                _logger.LogWarning("Melewati {Count} baris korup di {Date} ({Bytes} byte).", lines.Count - sendable.Count, date, corruptBytes);
            }

            // Fragmen akhir yang sudah lama tidak berubah = tulisan robek.
            var skippedPartialBytes = 0L;
            if (partialBytesHeld > 0 && IsFileStale(path))
            {
                _logger.LogWarning("Melewati fragmen robek {Bytes} byte di akhir {Date}.", partialBytesHeld, date);
                skippedPartialBytes = partialBytesHeld;
                newOffset += partialBytesHeld;
                partialBytesHeld = 0;
            }

            // Byte yang terpakai di pass ini: semua baris lengkap + fragmen
            // robek yang dilewati. Baris korup ikut maju (tidak bisa dikirim).
            var advancedOffset = offset;
            foreach (var line in lines)
            {
                advancedOffset += line.ByteLengthIncludingNewline;
            }

            advancedOffset += skippedPartialBytes;

            if (sendable.Count == 0)
            {
                // Tidak ada yang bisa dikirim dari tanggal ini.
                return (new DateCursor(newOffset, newLastKey ?? lastKey), sent, null);
            }

            foreach (var chunk in sendable.Chunk(_options.MaxBatchSize))
            {
                var (ok, failure) = await SendBatchAsync(
                    baseUri, token, date, chunk, cancellationToken).ConfigureAwait(false);
                if (!ok)
                {
                    // Gagal: cursor tetap di posisi sebelum chunk ini.
                    var failedCursor = new DateCursor(offset, lastKey);
                    return (failedCursor, sent, failure);
                }

                sent += chunk.Length;
                offset += chunk.Sum(l => l.ByteLengthIncludingNewline);
                lastKey = chunk[^1].Key;
            }

            // Semua chunk tanggal ini terkirim. Baris baru yang mungkin
            // ditulis Service selama pengiriman diambil siklus berikutnya
            // (cadence 60-120 detik) — tidak diburu di siklus yang sama.
            offset = advancedOffset;
            lastKey = newLastKey ?? lastKey;

            return (new DateCursor(offset, lastKey), sent, null);
        }
    }

    private async Task<(bool Ok, UploadCycleResult? Failure)> SendBatchAsync(
        Uri baseUri, string token, DateOnly date, TailLine[] chunk, CancellationToken cancellationToken)
    {
        var url = new Uri(baseUri, $"ingest/{Uri.EscapeDataString(_options.ClientId)}/activity/{date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}");
        var envelope = BuildEnvelope(chunk);
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        request.Content = new StringContent(envelope, Encoding.UTF8, "application/json");

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _consecutiveFailures++;
            _logger.LogWarning(ex, "Gagal menghubungi server ({Url}); backoff.", url);
            return (false, new UploadCycleResult(UploadCycleOutcome.BackedOff, NextBackoff(), 0,
                "Server tidak terjangkau."));
        }

        using (response)
        {
            if ((int)response.StatusCode == 401)
            {
                AuthProblem = true;
                _consecutiveFailures++;
                _logger.LogError("Server menjawab 401 (token tidak valid/dicabut).");
                return (false, new UploadCycleResult(UploadCycleOutcome.AuthProblem, NextBackoff(), 0,
                    "Token tidak valid/dicabut."));
            }

            if (!response.IsSuccessStatusCode)
            {
                _consecutiveFailures++;
                var status = (int)response.StatusCode;
                _logger.LogError("Server menjawab HTTP {Status} untuk {Url}; tidak retry buta.", status, url);
                return (false, new UploadCycleResult(UploadCycleOutcome.BackedOff, NextBackoff(), 0,
                    $"Server menjawab HTTP {status}."));
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            IngestResult? result;
            try
            {
                result = JsonSerializer.Deserialize<IngestResult>(body, ResponseJsonOptions);
            }
            catch (JsonException ex)
            {
                _consecutiveFailures++;
                _logger.LogError(ex, "Response server bukan JSON valid; backoff.");
                return (false, new UploadCycleResult(UploadCycleOutcome.BackedOff, NextBackoff(), 0,
                    "Response server bukan JSON valid."));
            }

            if (result is null || result.Accepted + result.Duplicates + result.Rejected != chunk.Length)
            {
                _consecutiveFailures++;
                _logger.LogError("Response server tidak cocok dengan batch ({Accepted}+{Duplicates}+{Rejected} != {Sent}); backoff.",
                    result?.Accepted, result?.Duplicates, result?.Rejected, chunk.Length);
                return (false, new UploadCycleResult(UploadCycleOutcome.BackedOff, NextBackoff(), 0,
                    "Response server tidak cocok dengan batch."));
            }

            if (result.Rejected > 0)
            {
                foreach (var error in result.Errors)
                {
                    _logger.LogWarning("Baris {Index} ditolak server ({Date}): {Reason}.", error.Index, date, error.Reason);
                }
            }

            _logger.LogInformation("Upload {Date}: accepted {Accepted}, duplicates {Duplicates}, rejected {Rejected}.",
                date, result.Accepted, result.Duplicates, result.Rejected);
            return (true, null);
        }
    }

    private static string BuildEnvelope(TailLine[] chunk)
    {
        // Baris diteruskan apa adanya (raw JSON) supaya field baru di masa
        // depan (mis. tag) tidak terbuang oleh uploader.
        var sb = new StringBuilder();
        sb.Append("{\"protocol_version\":1,\"lines\":[");
        for (var i = 0; i < chunk.Length; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            sb.Append(chunk[i].Text);
        }

        sb.Append("]}");
        return sb.ToString();
    }

    private List<DateOnly> ListDataDates(DateOnly today)
    {
        var dates = new List<DateOnly>();
        if (!Directory.Exists(_dataDirectory))
        {
            return dates;
        }

        foreach (var file in Directory.EnumerateFiles(_dataDirectory, "activity_*.jsonl"))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (name.Length == "activity_".Length + 10
                && DateOnly.TryParseExact(name["activity_".Length..], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                && date <= today)
            {
                dates.Add(date);
            }
        }

        dates.Sort();
        return dates;
    }

    private static bool IsFileStale(string path)
    {
        try
        {
            return DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > StalePartialThreshold;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private TimeSpan Cadence() => TimeSpan.FromSeconds(_options.CadenceSeconds);

    private TimeSpan NextBackoff()
    {
        var exponent = Math.Min(_consecutiveFailures, 10);
        var delaySeconds = Math.Min(
            (double)_options.MaxBackoffSeconds,
            BaseBackoffSeconds * Math.Pow(2, exponent));
        var jitter = Random.Shared.NextDouble() * JitterFraction * delaySeconds;
        return TimeSpan.FromSeconds(delaySeconds + jitter);
    }

    private sealed record IngestResult(int Accepted, int Duplicates, int Rejected, List<IngestError> Errors)
    {
        public IngestResult()
            : this(0, 0, 0, [])
        {
        }
    }

    private sealed record IngestError(int Index, string Reason)
    {
        public IngestError()
            : this(0, string.Empty)
        {
        }
    }
}
