using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WorkPulse.Core.Collection;
using WorkPulse.Core.Privacy;
using WorkPulse.Service.Configuration;
using WorkPulse.Service.Uploader;
using WorkPulse.Service.Update;

namespace WorkPulse.Service.LiveState;

/// <summary>
/// Reporter live-state: mengirim status SAAT INI (state/app/title/since dari
/// interval terbuka StateMachine) ke server, ada aktivitas atau tidak.
/// Kalau tidak ada input ≥3 menit, Agent sudah melaporkan DesktopIdle — jadi
/// yang dikirim adalah idle, bukan kekosongan.
///
/// Interval kirim TIDAK hardcoded: diambil dari server lewat
/// GET /clients/{id}/config (default 2000 ms) dan diambil ulang berkala.
/// Server yang menentukan — client hanya mengikuti. Nilai di luar
/// 500–60000 ms diabaikan; kalau server tidak terjangkau, dipakai nilai
/// terakhir yang diketahui.
///
/// JANGAN ganggu jalur uploader 90 detik / penulisan JSONL / interval-split:
/// reporter ini hanya MEMBACA snapshot StateMachine dan melakukan HTTP.
/// </summary>
public sealed class LiveStateReporter
{
    public const int DefaultIntervalMs = 2000;
    public const int MinIntervalMs = 500;
    public const int MaxIntervalMs = 60000;

    private const int SendFailureLogEvery = 30;

    private static readonly JsonSerializerOptions PayloadJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        // Field clock_* nullable: hilang dari payload bila belum ada
        // pengukuran (kontrak: hanya kirim bila sudah diukur).
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly StateMachine _stateMachine;
    private readonly ExclusionFilter _exclusionFilter;
    private readonly UploaderOptions _uploaderOptions;
    private readonly LiveStateOptions _liveOptions;
    private readonly ITokenStore _tokenStore;
    private readonly HttpClient _httpClient;
    private readonly IClock _clock;
    private readonly ILogger<LiveStateReporter> _logger;
    private readonly ISystemTimeSetter _systemTimeSetter;
    private readonly Func<bool> _isWindows;
    private readonly ServiceOptions? _serviceOptions;
    private readonly Func<string, string?> _agentVersionReader;

    private int _currentIntervalMs;
    private DateTimeOffset? _lastConfigFetch;
    private int _consecutiveFailures;
    private bool _tokenMissingLogged;

    /// <summary>Pengukuran selisih jam terakhir (null bila belum ada).</summary>
    private ClockMeasurement? _lastMeasurement;

    /// <summary>Ambang selisih jam terakhir dari server (detik); default 60.</summary>
    private int _clockThresholdSeconds = ClockSync.DefaultThresholdSeconds;

    /// <summary>Pengukuran selisih jam terakhir; null bila server belum pernah mengirim server_time.</summary>
    public ClockMeasurement? LastClockMeasurement => _lastMeasurement;

    /// <summary>Ambang selisih jam (detik) yang dipakai saat ini.</summary>
    public int ClockThresholdSeconds => _clockThresholdSeconds;

    /// <summary>Penanda "update available" terakhir yang sudah diteruskan (hindari spam tiap 30 detik).</summary>
    private UpdateInfo? _lastNotifiedUpdate;

    /// <summary>
    /// Dinaikkan saat GET config membawa field <c>update</c> dengan
    /// <c>available=true</c> dan versi/sha berbeda dari yang terakhir
    /// diberitahukan. Reporter hanya melaporkan — pengunduhan dan penukaran
    /// file sepenuhnya urusan <c>ClientUpdateService</c>; tidak ada unduhan
    /// di dalam <see cref="RefreshConfigAsync"/>.
    /// </summary>
    public event EventHandler<UpdateInfo>? UpdateAvailable;

    /// <param name="exclusionFilter">Filter pengecualian (Fase 5.1) — instance
    /// yang SAMA dengan yang dipakai <see cref="StateMachine"/> (singleton DI),
    /// supaya daftar dari server berlaku di state machine.</param>
    /// <param name="systemTimeSetter">Penyetel jam sistem (TimeSync).
    /// Null = default Windows (P/Invoke SetSystemTime); tes memakai fake.</param>
    /// <param name="isWindows">Cek platform untuk auto-adjust (TimeSync).
    /// Null = <see cref="OperatingSystem.IsWindows"/>; tes menginjeksi
    /// () => true untuk mensimulasikan Windows di Linux.</param>
    public LiveStateReporter(
        StateMachine stateMachine,
        ExclusionFilter exclusionFilter,
        IOptions<UploaderOptions> uploaderOptions,
        IOptions<LiveStateOptions> liveOptions,
        ITokenStore tokenStore,
        HttpClient httpClient,
        IClock clock,
        ILogger<LiveStateReporter> logger,
        ISystemTimeSetter? systemTimeSetter = null,
        Func<bool>? isWindows = null,
        IOptions<ServiceOptions>? serviceOptions = null,
        Func<string, string?>? agentVersionReader = null)
    {
        _stateMachine = stateMachine ?? throw new ArgumentNullException(nameof(stateMachine));
        _exclusionFilter = exclusionFilter ?? throw new ArgumentNullException(nameof(exclusionFilter));
        _uploaderOptions = uploaderOptions?.Value ?? throw new ArgumentNullException(nameof(uploaderOptions));
        _liveOptions = liveOptions?.Value ?? throw new ArgumentNullException(nameof(liveOptions));
        _tokenStore = tokenStore ?? throw new ArgumentNullException(nameof(tokenStore));
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _systemTimeSetter = systemTimeSetter ?? new WindowsSystemTimeSetter();
        _isWindows = isWindows ?? OperatingSystem.IsWindows;
        _serviceOptions = serviceOptions?.Value;
        _agentVersionReader = agentVersionReader ?? ClientUpdateService.ReadLocalAgentVersion;

        _currentIntervalMs = ClampInterval(_liveOptions.DefaultIntervalMs);
    }

    /// <summary>True bila ServerBaseUrl + ClientId terisi (sudah terdaftar).</summary>
    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(_uploaderOptions.ServerBaseUrl)
        && !string.IsNullOrWhiteSpace(_uploaderOptions.ClientId);

    /// <summary>Jeda kirim saat ini (ms): nilai terakhir dari server, atau default.</summary>
    public int CurrentIntervalMs => _currentIntervalMs;

    public TimeSpan CurrentInterval => TimeSpan.FromMilliseconds(_currentIntervalMs);

    /// <summary>Batas interval ke [500, 60000] ms (untuk nilai default lokal).</summary>
    internal static int ClampInterval(int ms) => Math.Clamp(ms, MinIntervalMs, MaxIntervalMs);

    /// <summary>
    /// Terapkan interval dari server: true bila nilai dalam [500, 60000] dan dipakai;
    /// false bila di luar batas (diabaikan, interval lama dipertahankan).
    /// </summary>
    internal bool TryApplyServerInterval(int ms)
    {
        if (ms is < MinIntervalMs or > MaxIntervalMs)
        {
            return false;
        }

        _currentIntervalMs = ms;
        return true;
    }

    /// <summary>Apakah sudah waktunya mengambil ulang interval dari server.</summary>
    public bool IsConfigRefreshDue() =>
        _lastConfigFetch is null
        || (_clock.Now - _lastConfigFetch.Value) >= TimeSpan.FromSeconds(_liveOptions.ConfigRefreshSeconds);

    /// <summary>Versi assembly Service; hanya fallback bila file Agent tidak terbaca.</summary>
    internal static string ServiceVersion =>
        typeof(LiveStateReporter).Assembly.GetName().Version?.ToString() ?? "unknown";

    /// <summary>
    /// Versi Agent terpasang, dibaca dari FileVersion executable Agent
    /// (<see cref="ServiceOptions.AgentExePath"/>) setiap kali dipakai —
    /// update Agent menukar file itu tanpa mengganti Service, jadi versi
    /// assembly Service akan selamanya tertinggal. Fallback ke versi
    /// Service bila path kosong / file tidak terbaca.
    /// </summary>
    public string AgentVersion
    {
        get
        {
            var exePath = _serviceOptions?.AgentExePath;
            if (!string.IsNullOrWhiteSpace(exePath))
            {
                var fileVersion = _agentVersionReader(exePath);
                if (!string.IsNullOrWhiteSpace(fileVersion))
                {
                    return fileVersion;
                }
            }

            return ServiceVersion;
        }
    }

    /// <summary>Snapshot interval terbuka saat ini (state/app/title/since).</summary>
    public LiveStateSnapshot BuildSnapshot() => _stateMachine.GetCurrentSnapshot();

    /// <summary>Payload JSON live-state dari snapshot (state sebagai angka).
    /// Tanpa pengukuran jam: tanpa field clock_* sama sekali.</summary>
    internal static string BuildPayloadJson(LiveStateSnapshot snapshot) =>
        BuildPayloadJson(snapshot, null);

    /// <summary>Payload JSON live-state + field clock_* bila ada pengukuran.</summary>
    internal static string BuildPayloadJson(LiveStateSnapshot snapshot, ClockMeasurement? clock) =>
        BuildPayloadJson(snapshot, clock, ServiceVersion);

    internal static string BuildPayloadJson(
        LiveStateSnapshot snapshot, ClockMeasurement? clock, string agentVersion)
    {
        var payload = new LiveStatePayload(
            (int)snapshot.State, snapshot.App, snapshot.Title, snapshot.Since, agentVersion,
            clock?.OffsetSeconds, clock?.ClientTime, clock?.ServerTime,
            clock?.ThresholdSeconds, clock?.ExceedsThreshold, clock?.SyncStatus);
        return JsonSerializer.Serialize(payload, PayloadJsonOptions);
    }

    /// <summary>
    /// Satu siklus: ambil ulang config bila sudah waktunya, lalu kirim live-state.
    /// Tidak pernah throw (kecuali cancellation): kegagalan hanya dicatat.
    /// Mengembalikan jeda sampai siklus berikutnya.
    /// </summary>
    public async Task<TimeSpan> SendCycleAsync(CancellationToken cancellationToken = default)
    {
        if (IsConfigRefreshDue())
        {
            try
            {
                await RefreshConfigAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Live state: gagal mengambil config dari server; memakai interval terakhir {IntervalMs} ms.", _currentIntervalMs);
            }
        }

        try
        {
            await SendLiveAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Live state: gagal mengirim status saat ini.");
        }

        return CurrentInterval;
    }

    /// <summary>
    /// Ambil interval dari GET /clients/{id}/config. True bila nilai baru diterapkan;
    /// false bila tidak terkonfigurasi / server tidak terjangkau / nilai tidak valid.
    /// Interval lama dipertahankan saat gagal.
    /// </summary>
    public async Task<bool> RefreshConfigAsync(CancellationToken cancellationToken = default)
    {
        _lastConfigFetch = _clock.Now;

        if (!IsConfigured)
        {
            return false;
        }

        if (!Uri.TryCreate(_uploaderOptions.ServerBaseUrl, UriKind.Absolute, out var baseUri))
        {
            return false;
        }

        var token = ReadTokenOrLog();
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        var url = new Uri(baseUri, $"clients/{Uri.EscapeDataString(_uploaderOptions.ClientId)}/config");
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(ex, "Live state: server tidak terjangkau saat mengambil config ({Url}).", url);
            return false;
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Live state: server menjawab HTTP {Status} untuk config; memakai interval terakhir {IntervalMs} ms.", (int)response.StatusCode, _currentIntervalMs);
                return false;
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            // Penanda update diteruskan apa pun hasil parse interval di bawah:
            // ketiadaan/ketidakvalidan live_interval_ms tidak boleh menahan
            // pemberitahuan update.
            NotifyUpdateIfAvailable(body);

            // Fase 5.1: daftar pengecualian dari server (field `exclusions`).
            // Field absen/tidak valid → daftar lama dipertahankan + warning;
            // daftar berubah → Info berisi JUMLAH rule (tanpa pola).
            ApplyExclusionsFromConfig(body);

            // TimeSync: ukur selisih jam dari field `server_time` (UTC)
            // + ambang `clock_threshold_seconds` (default 60). Dilakukan
            // SEBELUM cek interval supaya pengukuran tetap terjadi walau
            // interval di body tidak valid.
            ApplyClockMeasurementFromConfig(body);

            if (!TryParseConfigInterval(body, out var intervalMs))
            {
                _logger.LogWarning("Live state: response config bukan JSON valid / tanpa live_interval_ms; memakai interval terakhir {IntervalMs} ms.", _currentIntervalMs);
                return false;
            }

            if (!TryApplyServerInterval(intervalMs))
            {
                _logger.LogWarning("Live state: server meminta interval {ServerMs} ms (di luar 500–60000); diabaikan, memakai {IntervalMs} ms.", intervalMs, _currentIntervalMs);
                return false;
            }

            _logger.LogInformation("Live state: interval dari server {IntervalMs} ms.", _currentIntervalMs);
            return true;
        }
    }

    /// <summary>
    /// Kirim snapshot saat ini ke POST /live/{client_id}. True bila server menerima.
    /// </summary>
    public async Task<bool> SendLiveAsync(CancellationToken cancellationToken = default)
    {
        if (!IsConfigured)
        {
            return false;
        }

        if (!Uri.TryCreate(_uploaderOptions.ServerBaseUrl, UriKind.Absolute, out var baseUri))
        {
            return false;
        }

        var token = ReadTokenOrLog();
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        var snapshot = BuildSnapshot();
        var payloadJson = BuildPayloadJson(snapshot, _lastMeasurement, AgentVersion);
        var url = new Uri(baseUri, $"live/{Uri.EscapeDataString(_uploaderOptions.ClientId)}");
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Content = new StringContent(payloadJson, Encoding.UTF8, "application/json");

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            NoteFailure();
            LogSendFailure("Server tidak terjangkau.");
            return false;
        }

        using (response)
        {
            if ((int)response.StatusCode == 401)
            {
                NoteFailure();
                LogSendFailure("Server menjawab 401 (token tidak valid/dicabut).");
                return false;
            }

            if (!response.IsSuccessStatusCode)
            {
                NoteFailure();
                LogSendFailure($"Server menjawab HTTP {(int)response.StatusCode}.");
                return false;
            }

            _consecutiveFailures = 0;
            return true;
        }
    }

    /// <summary>Baca token; log warning sekali bila berkas token tidak ada.</summary>
    private string? ReadTokenOrLog()
    {
        string? token;
        try
        {
            token = _tokenStore.ReadToken();
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Live state: berkas token tidak bisa dibaca/dibuka.");
            return null;
        }

        if (string.IsNullOrWhiteSpace(token))
        {
            if (!_tokenMissingLogged)
            {
                _logger.LogWarning("Live state: token belum ada (client belum terdaftar).");
                _tokenMissingLogged = true;
            }

            return null;
        }

        _tokenMissingLogged = false;
        return token;
    }

    private void NoteFailure() => _consecutiveFailures++;

    /// <summary>
    /// Log kegagalan kirim: Warning pada kegagalan pertama, lalu tiap ke-30
    /// (sekitar 1 menit pada interval 2 detik) supaya log tidak dibanjiri.
    /// </summary>
    private void LogSendFailure(string detail)
    {
        if (_consecutiveFailures == 1 || _consecutiveFailures % SendFailureLogEvery == 0)
        {
            _logger.LogWarning("Live state: gagal mengirim status saat ini ({Detail}) — percobaan ke-{Attempt}.", detail, _consecutiveFailures);
        }
    }

    /// <summary>
    /// Perbarui filter pengecualian dari field <c>exclusions</c> di body
    /// config (Fase 5.1). Field absen/tidak valid → daftar lama dipertahankan
    /// + warning. Daftar berubah → Info berisi JUMLAH rule (tanpa pola).
    /// Daftar sama → diam (tidak ada log tiap refresh 30 detik).
    /// </summary>
    private void ApplyExclusionsFromConfig(string body)
    {
        if (!TryParseExclusions(body, out var rules) || rules is null)
        {
            _logger.LogWarning("Live state: field exclusions di config absen/tidak valid; daftar pengecualian lama dipertahankan.");
            return;
        }

        if (_exclusionFilter.Rules.SequenceEqual(rules))
        {
            return;
        }

        _exclusionFilter.SetRules(rules);
        _logger.LogInformation("Live state: daftar pengecualian diperbarui ({RuleCount} aturan).", rules.Count);
    }

    /// <summary>
    /// Baca field <c>exclusions</c> (array aturan) dari body JSON config.
    /// False bila field absen/bukan array/JSON tidak valid — termasuk bila
    /// array-nya tidak menghasilkan satu pun aturan valid (lihat
    /// <see cref="ExclusionFilter.TryParseJson"/>).
    /// </summary>
    internal static bool TryParseExclusions(string body, out IReadOnlyList<ExclusionRule>? rules)
    {
        rules = null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("exclusions", out var exclusions)
                || exclusions.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            // Pakai ulang parser dokumen ExclusionFilter (bentuk {"rules":[...]}).
            return ExclusionFilter.TryParseJson(
                """{"rules":""" + exclusions.GetRawText() + "}",
                out rules);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Ukur selisih jam dari field <c>server_time</c> (UTC, ISO 8601) di
    /// body config terhadap jam lokal (<see cref="IClock.Now"/>). Ambang
    /// diambil dari <c>clock_threshold_seconds</c> (default 60 bila absen/
    /// tidak valid). Tanpa server_time: tidak ada pengukuran (pengukuran
    /// lama dipertahankan — bukan dihapus). Bila |offset| melewati ambang
    /// dan platform Windows, jam sistem diset ke jam server.
    /// </summary>
    private void ApplyClockMeasurementFromConfig(string body)
    {
        if (!TryParseServerTime(body, out var serverTime))
        {
            return;
        }

        _clockThresholdSeconds = TryParseClockThreshold(body, out var threshold)
            ? threshold
            : ClockSync.DefaultThresholdSeconds;

        var measurement = ClockSync.Measure(_clock.Now, serverTime, _clockThresholdSeconds);
        _lastMeasurement = measurement;

        if (measurement.ExceedsThreshold)
        {
            TryAdjustSystemClock(serverTime, measurement);
        }
    }

    /// <summary>
    /// Client mengikuti jam server otomatis: set jam sistem ke jam server
    /// HANYA bila platform Windows. Gagal (tanpa hak admin / API gagal)
    /// hanya dicatat — tidak pernah throw ke pemanggil.
    /// </summary>
    private void TryAdjustSystemClock(DateTimeOffset serverTime, ClockMeasurement measurement)
    {
        if (!_isWindows())
        {
            return;
        }

        try
        {
            if (_systemTimeSetter.TrySetUtc(serverTime))
            {
                _logger.LogInformation(
                    "TimeSync: jam sistem disesuaikan ke jam server (offset {OffsetSeconds} detik, ambang {ThresholdSeconds} detik).",
                    measurement.OffsetSeconds, measurement.ThresholdSeconds);
            }
            else
            {
                _logger.LogWarning(
                    "TimeSync: gagal menyesuaikan jam sistem ke jam server (offset {OffsetSeconds} detik) — perlu hak admin.",
                    measurement.OffsetSeconds);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "TimeSync: penyesuaian jam sistem gagal.");
        }
    }

    /// <summary>Baca field <c>server_time</c> (string ISO 8601) dari body JSON config.</summary>
    internal static bool TryParseServerTime(string body, out DateTimeOffset serverTime)
    {
        serverTime = default;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("server_time", out var prop)
                || prop.ValueKind != JsonValueKind.String
                || !DateTimeOffset.TryParse(prop.GetString(), out serverTime))
            {
                return false;
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Baca field <c>clock_threshold_seconds</c> (int 1–3600) dari body JSON config.</summary>
    internal static bool TryParseClockThreshold(string body, out int thresholdSeconds)
    {
        thresholdSeconds = ClockSync.DefaultThresholdSeconds;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("clock_threshold_seconds", out var prop)
                || prop.ValueKind != JsonValueKind.Number
                || !prop.TryGetInt32(out thresholdSeconds)
                || !ClockSync.IsValidThreshold(thresholdSeconds))
            {
                thresholdSeconds = ClockSync.DefaultThresholdSeconds;
                return false;
            }

            return true;
        }
        catch (JsonException)
        {
            thresholdSeconds = ClockSync.DefaultThresholdSeconds;
            return false;
        }
    }

    /// <summary>Baca live_interval_ms dari body JSON config. False bila tidak ada/bukan angka.</summary>
    internal static bool TryParseConfigInterval(string body, out int intervalMs)
    {
        intervalMs = 0;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("live_interval_ms", out var prop))
            {
                return false;
            }

            if (prop.ValueKind != JsonValueKind.Number || !prop.TryGetInt32(out intervalMs))
            {
                return false;
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Teruskan penanda update ke <see cref="UpdateAvailable"/> bila body
    /// membawa field <c>update</c> yang valid dan berbeda dari yang terakhir
    /// diberitahukan. Best-effort: kegagalan subscriber tidak mengganggu
    /// pengambilan config.
    /// </summary>
    private void NotifyUpdateIfAvailable(string body)
    {
        if (!TryParseUpdateInfo(body, out var info) || info is null)
        {
            return;
        }

        if (_lastNotifiedUpdate is not null
            && string.Equals(_lastNotifiedUpdate.Version, info.Version, StringComparison.Ordinal)
            && string.Equals(_lastNotifiedUpdate.Sha256, info.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _lastNotifiedUpdate = info;
        try
        {
            UpdateAvailable?.Invoke(this, info);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Live state: penanda update {Version} gagal diteruskan ke updater.", info.Version);
        }
    }

    /// <summary>
    /// Baca field <c>update</c> dari body JSON config. True hanya bila
    /// <c>available=true</c> dan <c>version</c>/<c>sha256</c>/<c>url</c> terisi;
    /// <c>min_service_version</c> dan <c>size_bytes</c> opsional.
    /// </summary>
    internal static bool TryParseUpdateInfo(string body, out UpdateInfo? info)
    {
        info = null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("update", out var update)
                || update.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!update.TryGetProperty("available", out var available)
                || available.ValueKind != JsonValueKind.True)
            {
                return false;
            }

            var version = GetStringProperty(update, "version");
            var sha256 = GetStringProperty(update, "sha256");
            var url = GetStringProperty(update, "url");
            if (string.IsNullOrWhiteSpace(version)
                || string.IsNullOrWhiteSpace(sha256)
                || string.IsNullOrWhiteSpace(url))
            {
                return false;
            }

            var minServiceVersion = GetStringProperty(update, "min_service_version");
            long sizeBytes = 0;
            if (update.TryGetProperty("size_bytes", out var size)
                && size.ValueKind == JsonValueKind.Number)
            {
                size.TryGetInt64(out sizeBytes);
            }

            long sequence = 0;
            if (update.TryGetProperty("sequence", out var seq) && seq.ValueKind == JsonValueKind.Number)
            {
                seq.TryGetInt64(out sequence);
            }
            info = new UpdateInfo(version, sha256, url, minServiceVersion, sizeBytes,
                sequence, GetStringProperty(update, "kind") ?? "update",
                GetStringProperty(update, "key_id"));
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? GetStringProperty(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    /// <summary>Payload POST /live. Field clock_* nullable: hilang dari JSON
    /// bila null (DefaultIgnoreCondition.WhenWritingNull) — hanya dikirim
    /// bila sudah ada pengukuran TimeSync.</summary>
    private sealed record LiveStatePayload(
        int State,
        string App,
        string Title,
        DateTimeOffset Since,
        string AgentVersion,
        double? ClockOffsetSeconds = null,
        DateTimeOffset? ClockLastClientTime = null,
        DateTimeOffset? ClockServerTime = null,
        int? ClockThresholdSeconds = null,
        bool? ClockExceedsThreshold = null,
        string? ClockSyncStatus = null);
}
