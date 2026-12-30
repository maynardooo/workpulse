using System.Text.Json;
using Microsoft.Extensions.Logging;
using WorkPulse.Server.Auth;
using WorkPulse.Server.Models;
using WorkPulse.Server.Services;
using WorkPulse.Server.Storage;

namespace WorkPulse.Server.Endpoints;

/// <summary>
/// Endpoint POST /ingest/{client_id}/{artifact_type}/{date}.
/// Menerima envelope upload, memvalidasi setiap baris, melakukan dedupe,
/// menuliskan ke JSONL lalu SQLite, dan mengembalikan response ringkasan.
/// Validasi per baris (T1/S2): state harus dikenal, app/title dibatasi
/// panjangnya, dur harus konsisten dengan (end-start) dalam ±2 detik,
/// tanggal start harus sama dengan tanggal route, start/end dalam jendela
/// ±1 hari dari tanggal route dan tidak di masa depan. Satu baris beracun
/// ditolak per baris — tidak pernah menggagalkan seluruh batch (T1).
/// Catch-all 500 mengembalikan pesan generik + correlation_id (T3); detail
/// exception hanya masuk log server-side.
/// </summary>
public sealed class IngestEndpoint
{
    private const int MaxBatchSize = 500;
    private const string SupportedArtifactType = "activity";
    private const int SupportedProtocolVersion = 1;

    // S2: batas validasi per baris.
    private const int MaxAppLength = 512;
    private const int MaxTitleLength = 1024;
    private const double DurToleranceSeconds = 2.0;
    private const int FutureToleranceMinutes = 5;

    private readonly TokenStore _tokenStore;
    private readonly JsonlStorage _jsonlStorage;
    private readonly SqliteStorage _sqliteStorage;
    private readonly LockManager _lockManager;
    private readonly ILogger<IngestEndpoint> _logger;
    private readonly ExclusionListProvider _exclusionProvider;
    private readonly IServerTime _serverTime;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        // T1: angka tak dikenal (mis. state 99/6) harus jadi JsonException
        // -> ditolak per baris, bukan lolos lalu meledak di StateToString.
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false) },
    };

    /// <param name="serverTime">Waktu server (zona efektif). Opsional mengikuti
    /// pola exclusionProvider: null berarti deteksi lokal saja (tanpa file
    /// override) — dipakai tes yang membangun endpoint langsung; produksi
    /// menyuntikkan singleton DI.</param>
    public IngestEndpoint(
        TokenStore tokenStore,
        JsonlStorage jsonlStorage,
        SqliteStorage sqliteStorage,
        LockManager lockManager,
        ILogger<IngestEndpoint> logger,
        ExclusionListProvider? exclusionProvider = null,
        IServerTime? serverTime = null)
    {
        _tokenStore = tokenStore;
        _jsonlStorage = jsonlStorage;
        _sqliteStorage = sqliteStorage;
        _lockManager = lockManager;
        _logger = logger;
        _serverTime = serverTime ?? new ServerTime(null);
        _exclusionProvider = exclusionProvider ?? new ExclusionListProvider(dataRoot: null);
    }

    public async Task<IResult> HandleAsync(
        string clientId,
        string artifactType,
        string date,
        HttpRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            return await HandleAsyncCore(clientId, artifactType, date, request, cancellationToken);
        }
        catch (Exception ex)
        {
            // T3: jangan bocorkan tipe/pesan exception ke pemanggil (endpoint
            // ini bisa dipanggil siapa pun di LAN tanpa auth).
            var traceId = request.HttpContext.TraceIdentifier;
            _logger.LogError(ex, "Unhandled exception pada /ingest {TraceId}", traceId);
            return Results.Json(new { error = "Internal server error", correlation_id = traceId }, statusCode: 500);
        }
    }

    private async Task<IResult> HandleAsyncCore(
        string clientId,
        string artifactType,
        string date,
        HttpRequest request,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(artifactType, SupportedArtifactType, StringComparison.OrdinalIgnoreCase))
        {
            return Results.Json(new { error = $"Artifact type '{artifactType}' tidak didukung. Hanya '{SupportedArtifactType}' yang diterima." }, statusCode: 400);
        }

        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", out var routeDate))
        {
            return Results.Json(new { error = $"Format tanggal '{date}' tidak valid. Gunakan YYYY-MM-DD." }, statusCode: 400);
        }

        var authHeader = request.Headers.Authorization.ToString();
        string? token = null;
        if (!string.IsNullOrEmpty(authHeader) && authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            token = authHeader["Bearer ".Length..].Trim();
        }

        if (!_tokenStore.TryValidate(clientId, token, out var isValid) || !isValid)
        {
            // WP-UPL-001: token client tidak valid / belum enroll.
            return Results.Json(new { error = "Unauthorized", code = "WP-UPL-001" }, statusCode: 401);
        }

        using var reader = new StreamReader(request.Body);
        var body = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);

        JsonDocument envelopeDoc;
        try
        {
            envelopeDoc = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return Results.Json(new { error = "Body JSON tidak valid." }, statusCode: 400);
        }

        var root = envelopeDoc.RootElement;

        if (!root.TryGetProperty("protocol_version", out var versionProp))
        {
            return Results.Json(new { error = "Field protocol_version wajib ada." }, statusCode: 400);
        }

        // T3: GetInt32() melempar InvalidOperationException bila nilainya
        // bukan angka (mis. string) — dulu jadi 500; sekarang 400.
        if (versionProp.ValueKind != JsonValueKind.Number || !versionProp.TryGetInt32(out var protocolVersion))
        {
            return Results.Json(new { error = "Field protocol_version wajib ada dan harus angka." }, statusCode: 400);
        }
        if (protocolVersion != SupportedProtocolVersion)
        {
            return Results.Json(new { error = $"protocol_version {protocolVersion} tidak didukung. Versi yang didukung: {SupportedProtocolVersion}." }, statusCode: 400);
        }

        if (!root.TryGetProperty("lines", out var linesProp) || linesProp.ValueKind != JsonValueKind.Array)
        {
            return Results.Json(new { error = "Field lines wajib ada dan harus berupa array." }, statusCode: 400);
        }

        var linesArray = linesProp.EnumerateArray().ToList();

        if (linesArray.Count > MaxBatchSize)
        {
            return Results.Json(new { error = $"Batch melebihi batas maksimal {MaxBatchSize} baris." }, statusCode: 413);
        }

        var semaphore = _lockManager.GetLock(clientId, date);
        await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ProcessBatchAsync(clientId, date, routeDate, linesArray, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            semaphore.Release();
        }
    }

    private async Task<IResult> ProcessBatchAsync(
        string clientId,
        string date,
        DateOnly routeDate,
        List<JsonElement> lines,
        CancellationToken cancellationToken)
    {
        var accepted = 0;
        var duplicates = 0;
        var rejected = 0;
        var excluded = 0;
        var errors = new List<RejectionError>();
        var newLines = new List<(ActivityLine Line, int Index)>();
        var now = DateTimeOffset.UtcNow;

        // Fase 5.1: daftar efektif dibaca sekali per batch (bukan per baris).
        var exclusionRules = _exclusionProvider.GetRules();

        // S2: jendela wajar start/end — ±1 hari dari tanggal route (WIB).
        var windowStart = _serverTime.StartOfDay(routeDate.AddDays(-1));
        var windowEnd = _serverTime.EndOfDay(routeDate.AddDays(1));
        var futureLimit = now.AddMinutes(FutureToleranceMinutes);

        for (var i = 0; i < lines.Count; i++)
        {
            var lineElement = lines[i];
            ActivityLine? line;

            try
            {
                line = lineElement.Deserialize<ActivityLine>(JsonOptions);
            }
            catch (JsonException ex)
            {
                rejected++;
                errors.Add(new RejectionError { Index = i, Reason = $"JSON tidak valid: {ex.Message}" });
                continue;
            }

            if (line is null)
            {
                rejected++;
                errors.Add(new RejectionError { Index = i, Reason = "Baris kosong atau tidak dapat di-deserialisasi." });
                continue;
            }

            string? validationError = null;
            if (!Enum.IsDefined(line.State))
                validationError = "Field 'state' tidak dikenal.";
            else if (line.App == null)
                validationError = "Field 'app' wajib diisi.";
            else if (line.Title == null)
                validationError = "Field 'title' wajib diisi.";
            else if (line.App.Length > MaxAppLength)
                validationError = $"Field 'app' maksimal {MaxAppLength} karakter.";
            else if (line.Title.Length > MaxTitleLength)
                validationError = $"Field 'title' maksimal {MaxTitleLength} karakter.";
            else if (line.End < line.Start)
                validationError = "Field 'end' harus lebih besar atau sama dengan 'start'.";
            else if (line.Dur < 0)
                validationError = "Field 'dur' tidak boleh negatif.";
            else if (Math.Abs(line.Dur - (line.End - line.Start).TotalSeconds) > DurToleranceSeconds)
                validationError = "Field 'dur' tidak konsisten dengan 'start'/'end'.";
            // Tanggal route adalah tanggal lokal client (file activity_{date}.jsonl);
            // bandingkan tanggal kalender 'start' dalam offset-nya sendiri, bukan
            // dalam zona server — kalau tidak, baris pagi yang sah ditolak bila
            // zona server berbeda dari zona client (mis. server UTC, client +07:00).
            else if (DateOnly.FromDateTime(line.Start.DateTime) != routeDate)
                validationError = "Tanggal 'start' harus sama dengan tanggal route.";
            else if (line.Start < windowStart || line.End > windowEnd)
                validationError = "Field 'start'/'end' di luar jendela wajar (±1 hari dari tanggal route).";
            else if (line.Start > futureLimit || line.End > futureLimit)
                validationError = "Field 'start'/'end' tidak boleh di masa depan.";

            if (validationError is not null)
            {
                rejected++;
                errors.Add(new RejectionError { Index = i, Reason = validationError });
                continue;
            }

            // Fase 5.1 (defense-in-depth): baris dari aplikasi yang
            // dikecualikan dibuang SEBELUM tulis JSONL/SQLite — melindungi
            // penyimpanan dari client lama yang belum mengenal exclusion.
            // Dihitung sebagai `excluded` di respons (bukan `rejected`:
            // barisnya valid, hanya kebijakannya yang melarang).
            if (ExclusionMatcher.IsExcluded(line.App, line.Title, exclusionRules))
            {
                excluded++;
                continue;
            }

            // T1: kegagalan storage pada satu baris menolak baris itu saja,
            // bukan seluruh batch.
            bool exists;
            try
            {
                exists = _sqliteStorage.LineExists(clientId, line);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "LineExists gagal untuk baris {Index} client {ClientId}", i, clientId);
                rejected++;
                errors.Add(new RejectionError { Index = i, Reason = "Gagal memeriksa duplikat baris." });
                continue;
            }

            if (exists)
            {
                duplicates++;
                continue;
            }

            newLines.Add((line, i));
            accepted++;
        }

        if (newLines.Count > 0)
        {
            await _jsonlStorage.AppendLinesAsync(clientId, date, newLines.Select(x => x.Line).ToList(), cancellationToken).ConfigureAwait(false);

            foreach (var (line, index) in newLines)
            {
                try
                {
                    _sqliteStorage.InsertLine(clientId, line);
                }
                catch (Exception ex)
                {
                    // Pertahanan terakhir: validasi di atas sudah menolak state
                    // tak dikenal, jadi jalur ini praktis tak terjangkau. Bila
                    // terjadi, baris sudah terlanjur masuk JSONL (divergensi
                    // JSONL vs SQLite — wilayah R14/S7) — hitung sebagai
                    // ditolak dan catat, jangan 500-kan batch.
                    _logger.LogError(ex, "InsertLine gagal untuk baris {Index} client {ClientId}", index, clientId);
                    accepted--;
                    rejected++;
                    errors.Add(new RejectionError { Index = index, Reason = "Gagal menyimpan baris." });
                }
            }
        }

        if (accepted > 0)
        {
            _sqliteStorage.UpdateLastSeen(clientId);
        }

        // Fase 5.1: log hanya JUMLAH baris yang dikecualikan — tanpa app/title.
        if (excluded > 0)
        {
            _logger.LogInformation("Ingest client {ClientId}: {Excluded} baris dikecualikan (Fase 5.1), tidak ditulis.", clientId, excluded);
        }

        var response = new IngestResponse
        {
            Accepted = accepted,
            Duplicates = duplicates,
            Rejected = rejected,
            Excluded = excluded,
            Errors = errors
        };

        return Results.Json(response);
    }
}
