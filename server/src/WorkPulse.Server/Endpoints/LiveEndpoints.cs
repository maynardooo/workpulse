using System.Text.Json;
using Microsoft.Extensions.Logging;
using WorkPulse.Server.Auth;
using WorkPulse.Server.Models;
using WorkPulse.Server.Services;
using WorkPulse.Server.Storage;

namespace WorkPulse.Server.Endpoints;

/// <summary>
/// Endpoint live-state + config interval live:
/// - POST /live/{client_id} (auth Bearer, sama seperti /ingest)
/// - GET /clients/{client_id}/live (tanpa auth, seperti read endpoint lain)
/// - GET /clients/{client_id}/config (auth Bearer) — membawa field `update`
///   bila ada versi Agent lebih baru di manifest (Fase 3.3, WP-UPD-007).
/// - POST /clients/{client_id}/config dan POST /config: WAJIB sesi admin +
///   CSRF (WP-AUTH-007, DIPUTUSKAN Fase 2.1 — sesuai AdminAuthMiddleware).
///   Komentar lama ("TANPA auth tambahan ... Siapa pun di LAN bisa mengubah
///   interval") sudah kedaluwarsa dan dihapus: middleware TIDAK pernah
///   membebaskan kedua POST ini. Selain itu client_id yang dituju harus
///   terdaftar (S-3/WP-AUTH-010): client arbitrer ditolak 400.
/// </summary>
public sealed class LiveEndpoints
{
    private readonly TokenStore _tokenStore;
    private readonly LiveStateStore _liveStateStore;
    private readonly SqliteStorage _sqliteStorage;
    private readonly ILogger<LiveEndpoints> _logger;
    private readonly UpdateManifestStore? _updateManifestStore;
    private readonly ExclusionListProvider _exclusionProvider;

    /// <param name="exclusionProvider">Penyedia daftar pengecualian (Fase 5.1).
    /// Opsional mengikuti pola <paramref name="updateManifestStore"/>: null
    /// berarti provider default saja (tanpa file override) — dipakai tes yang
    /// membangun endpoint langsung; produksi menyuntikkan singleton DI.</param>
    public LiveEndpoints(TokenStore tokenStore, LiveStateStore liveStateStore, SqliteStorage sqliteStorage, ILogger<LiveEndpoints> logger, UpdateManifestStore? updateManifestStore = null, ExclusionListProvider? exclusionProvider = null)
    {
        _tokenStore = tokenStore ?? throw new ArgumentNullException(nameof(tokenStore));
        _liveStateStore = liveStateStore ?? throw new ArgumentNullException(nameof(liveStateStore));
        _sqliteStorage = sqliteStorage ?? throw new ArgumentNullException(nameof(sqliteStorage));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _updateManifestStore = updateManifestStore;
        _exclusionProvider = exclusionProvider ?? new ExclusionListProvider(dataRoot: null);
    }

    /// <summary>
    /// Jawaban 500 generik (T3): tanpa tipe/pesan exception; detail hanya di log.
    /// </summary>
    private IResult InternalError(HttpRequest request, Exception ex)
    {
        var traceId = request.HttpContext.TraceIdentifier;
        _logger.LogError(ex, "Unhandled exception {TraceId}", traceId);
        return Results.Json(new { error = "Internal server error", correlation_id = traceId }, statusCode: 500);
    }

    public async Task<IResult> HandleLivePostAsync(string clientId, HttpRequest request, CancellationToken cancellationToken)
    {
        try
        {
            return await HandleLivePostCoreAsync(clientId, request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return InternalError(request, ex);
        }
    }

    private async Task<IResult> HandleLivePostCoreAsync(string clientId, HttpRequest request, CancellationToken cancellationToken)
    {
        if (!IsAuthorized(clientId, request))
        {
            // WP-UPL-001: token client tidak valid / belum enroll.
            return Results.Json(new { error = "Unauthorized", code = "WP-UPL-001" }, statusCode: 401);
        }

        using var reader = new StreamReader(request.Body);
        var body = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);

        if (!TryParseLivePayload(clientId, body, out var liveState, out var error))
        {
            return Results.Json(new { error }, statusCode: 400);
        }

        // Fase 5.1 (defense-in-depth): gosok app/title yang dikecualikan
        // SEBELUM disimpan — live state tidak boleh membocorkan aplikasi
        // yang dikecualikan (mis. dari client lama yang belum mengenal
        // exclusion). Dikosongkan (""), sama seperti snapshot excluded di
        // client (StateMachine.GetCurrentSnapshot); model LiveState memakai
        // string non-null, jadi null tidak dipakai.
        if (ExclusionMatcher.IsExcluded(liveState!.App, liveState.Title, _exclusionProvider.GetRules()))
        {
            liveState = liveState with { App = "", Title = "" };
        }

        _liveStateStore.Set(liveState!);

        // Versi agent PERSISTEN (bukan hanya memori): simpan ke SQLite
        // supaya tetap tampil setelah restart server. Absennya versi di
        // payload lama TIDAK menghapus versi yang sudah tersimpan.
        if (liveState!.AgentVersion is not null)
        {
            _sqliteStorage.SetAgentVersion(clientId, liveState.AgentVersion, liveState.UpdatedAt);
        }

        // Selisih jam PERSISTEN (bukan hanya memori): simpan ke SQLite
        // supaya tetap tampil setelah restart server. Payload tanpa field
        // clock (atau field-nya tidak valid) TIDAK menghapus offset yang
        // sudah tersimpan.
        if (liveState!.ClockOffset is not null)
        {
            _sqliteStorage.SetClockOffset(liveState.ClockOffset);
        }

        return Results.Ok(new { ok = true });
    }

    public IResult GetLive(string clientId)
    {
        if (!_liveStateStore.TryGet(clientId, out var state) || state is null)
        {
            return Results.NotFound(new { error = $"Belum ada live state untuk client '{clientId}'." });
        }

        // Offset jam dari SQLite (persist, bukan hanya memori): null bila
        // client ini belum pernah melapor field clock_*.
        var clock = _sqliteStorage.GetClockOffset(clientId);
        return Results.Ok(new
        {
            client_id = state.ClientId,
            state = state.State,
            app = state.App,
            title = state.Title,
            since = state.Since,
            updated_at = state.UpdatedAt,
            // Versi dari live terakhir; jatuh ke versi tersimpan di SQLite
            // bila client ini pernah melapor versi tapi payload terakhir
            // tidak membawanya (client lama).
            agent_version = state.AgentVersion
                ?? _sqliteStorage.GetAgentVersion(clientId)?.Version,
            clock_offset_seconds = clock?.OffsetSeconds,
            clock_last_client_time = clock?.ClientTime.ToString("O"),
            clock_server_time = clock?.ServerTime.ToString("O"),
            clock_threshold_seconds = clock?.ThresholdSeconds,
            clock_exceeds_threshold = clock?.ExceedsThreshold,
            clock_sync_status = clock?.SyncStatus,
        });
    }

    public IResult GetConfig(string clientId, HttpRequest request)
    {
        if (!IsAuthorized(clientId, request))
        {
            // WP-UPL-001: token client tidak valid / belum enroll.
            return Results.Json(new { error = "Unauthorized", code = "WP-UPL-001" }, statusCode: 401);
        }

        var (intervalMs, source) = GetEffectiveInterval(clientId);

        // Fase 5.1: GetConfig SELALU menyertakan field `exclusions` (array
        // aturan) — client memperbarui filter-nya dari sini tiap refresh
        // config (~30 detik); bila server tidak terjangkau, client memakai
        // daftar default terkompilasinya.
        var exclusions = _exclusionProvider.GetRules()
            .Select(r => new { kind = r.Kind, pattern = r.Pattern })
            .ToList();

        // Fase 3.3: penanda "update available" utama — field `update` hanya
        // ada bila manifest ada dan versi client lebih lama (atau belum
        // pernah melapor versi). Tanpa manifest / versi sudah terbaru,
        // respons tetap seperti dulu (tanpa field `update`).
        // server_time (UTC, ISO 8601): patokan sinkronisasi jam client —
        // client membandingkan dengan jam lokalnya (UTC) dan membetulkan
        // bila selisih melewati ambang. UTC dipilih supaya tidak bergantung
        // pada zona waktu server/client.
        var serverTime = DateTimeOffset.UtcNow.ToString("O");

        // Ambang selisih jam (detik) untuk client ini: dari pengaturan
        // admin (productivity_settings, default 60) — client memakainya
        // untuk menilai offset dan menyesuaikan jamnya sendiri.
        var clockThreshold = ClockThreshold.ParseOrDefault(
            _sqliteStorage.GetProductivitySetting(ClockThreshold.SettingKey));
        var update = BuildUpdateInfo(clientId);
        if (update is null)
        {
            return Results.Ok(new { client_id = clientId, live_interval_ms = intervalMs, source, exclusions, server_time = serverTime, clock_threshold_seconds = clockThreshold });
        }

        return Results.Ok(new { client_id = clientId, live_interval_ms = intervalMs, source, exclusions, update, server_time = serverTime, clock_threshold_seconds = clockThreshold });
    }

    /// <summary>Field `update` untuk GetConfig (Fase 3.3): null bila tidak
    /// ada manifest atau versi client sudah terbaru. Versi client diambil
    /// dari `agent_version` tersimpan di SQLite; bila belum ada versi
    /// tersimpan, info update disertakan bila manifest ada.
    /// `min_service_version` + `size_bytes` ikut disertakan (bila ada di
    /// manifest) — client memakainya untuk cek WP-UPD-005 dan batas unduhan;
    /// tanpa keduanya kedua pengaman itu tidak pernah aktif.</summary>
    private object? BuildUpdateInfo(string clientId)
    {
        var manifest = _updateManifestStore?.Manifest;
        if (manifest is null)
        {
            return null;
        }

        var storedVersion = _sqliteStorage.GetAgentVersion(clientId)?.Version;
        // Paket rollback bertanda tangan ditawarkan walau versinya lebih
        // rendah; Service memverifikasi tanda tangan + sequence sebelum pasang.
        if (manifest.Kind != "rollback"
            && !UpdateManifestStore.IsNewerThan(manifest.Version, storedVersion))
        {
            return null;
        }

        return new
        {
            available = true,
            version = manifest.Version,
            sha256 = manifest.Agent.Sha256,
            url = manifest.Agent.Url,
            min_service_version = manifest.MinServiceVersion,
            size_bytes = manifest.Agent.SizeBytes,
            sequence = manifest.Sequence,
            kind = manifest.Kind,
            key_id = manifest.KeyId,
        };
    }

    public async Task<IResult> SetClientConfigAsync(string clientId, HttpRequest request, CancellationToken cancellationToken)
    {
        try
        {
            return await SetClientConfigCoreAsync(clientId, request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return InternalError(request, ex);
        }
    }

    private async Task<IResult> SetClientConfigCoreAsync(string clientId, HttpRequest request, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(request.Body);
        var body = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);

        if (!TryParseConfigInterval(body, out var intervalMs, out var error))
        {
            return Results.Json(new { error }, statusCode: 400);
        }

        // S-3/WP-AUTH-010: client_id di route harus terdaftar.
        // Tanpa ini siapa pun (admin yang salah ketik sekalipun) bisa
        // membuat baris live_config untuk client yang tidak ada.
        if (!_tokenStore.IsKnownClient(clientId))
        {
            return Results.Json(new { error = $"Client '{clientId}' tidak dikenal (belum terdaftar).", code = "WP-AUTH-010" }, statusCode: 400);
        }

        _sqliteStorage.SetLiveIntervalMs(clientId, intervalMs);
        return Results.Ok(new { client_id = clientId, live_interval_ms = intervalMs, scope = "client" });
    }

    public async Task<IResult> SetGlobalConfigAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        try
        {
            return await SetGlobalConfigCoreAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return InternalError(request, ex);
        }
    }

    private async Task<IResult> SetGlobalConfigCoreAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(request.Body);
        var body = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);

        // Body di-parse SEKALI (dulu 2x: sekali untuk client_id, sekali
        // untuk interval — temuan S-3).
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return Results.Json(new { error = "Body JSON tidak valid." }, statusCode: 400);
        }

        using (doc)
        {
            string? targetClientId = null;
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("client_id", out var clientProp)
                && clientProp.ValueKind == JsonValueKind.String)
            {
                targetClientId = clientProp.GetString();
            }

            if (!TryParseConfigInterval(doc.RootElement, out var intervalMs, out var error))
            {
                return Results.Json(new { error }, statusCode: 400);
            }

            if (!string.IsNullOrWhiteSpace(targetClientId))
            {
                // S-3/WP-AUTH-010: client_id arbitrer ditolak — hanya client
                // terdaftar yang boleh di-override lewat jalur global.
                if (!_tokenStore.IsKnownClient(targetClientId))
                {
                    return Results.Json(new { error = $"Client '{targetClientId}' tidak dikenal (belum terdaftar).", code = "WP-AUTH-010" }, statusCode: 400);
                }

                _sqliteStorage.SetLiveIntervalMs(targetClientId, intervalMs);
                return Results.Ok(new { client_id = targetClientId, live_interval_ms = intervalMs, scope = "client" });
            }

            _sqliteStorage.SetLiveIntervalMs(LiveIntervalConfig.GlobalKey, intervalMs);
            return Results.Ok(new { client_id = LiveIntervalConfig.GlobalKey, live_interval_ms = intervalMs, scope = "global" });
        }
    }

    internal (int IntervalMs, string Source) GetEffectiveInterval(string clientId)
    {
        var clientMs = _sqliteStorage.GetLiveIntervalMs(clientId);
        if (clientMs.HasValue)
        {
            return (clientMs.Value, "client");
        }

        var globalMs = _sqliteStorage.GetLiveIntervalMs(LiveIntervalConfig.GlobalKey);
        if (globalMs.HasValue)
        {
            return (globalMs.Value, "global");
        }

        return (LiveIntervalConfig.DefaultMs, "default");
    }

    private bool IsAuthorized(string clientId, HttpRequest request)
    {
        var authHeader = request.Headers.Authorization.ToString();
        string? token = null;
        if (!string.IsNullOrEmpty(authHeader) && authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            token = authHeader["Bearer ".Length..].Trim();
        }

        return _tokenStore.TryValidate(clientId, token, out var isValid) && isValid;
    }

    /// <summary>
    /// Panjang maksimum agent_version yang diterima (karakter).
    /// </summary>
    public const int MaxAgentVersionLength = 32;

    /// <summary>
    /// Bersihkan nilai agent_version dari client: trim, lalu terima hanya
    /// bila tidak kosong, ≤32 karakter, dan hanya berisi karakter aman
    /// (huruf, angka, titik, strip, underscore, plus — bentuk versi
    /// semver + metadata build). Nilai aneh DIABAIKAN (null), bukan error:
    /// payload lama/tanpa versi tetap 200, dan tidak ada 500.
    /// </summary>
    internal static string? SanitizeAgentVersion(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        if (trimmed.Length > MaxAgentVersionLength)
        {
            return null;
        }

        foreach (var c in trimmed)
        {
            var safe = char.IsLetterOrDigit(c) || c is '.' or '-' or '_' or '+';
            if (!safe)
            {
                return null;
            }
        }

        return trimmed;
    }

    /// <summary>
    /// Parse body POST /live: {state (0-5), app, title, since (ISO 8601)}.
    /// False + pesan error bila field hilang / tidak valid.
    /// Field `agent_version` OPSIONAL: bila ada dan bersih, ikut disimpan;
    /// bila absen/kosong/tidak aman, diabaikan (null) — bukan error.
    /// Field lain yang tidak dikenal diabaikan.
    /// </summary>
    internal static bool TryParseLivePayload(string clientId, string body, out LiveState? liveState, out string? error)
    {
        liveState = null;
        error = null;

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            error = "Body JSON tidak valid.";
            return false;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (!root.TryGetProperty("state", out var stateProp)
                || stateProp.ValueKind != JsonValueKind.Number
                || !stateProp.TryGetInt32(out var state)
                || state is < 0 or > 5)
            {
                error = "Field 'state' wajib ada dan harus angka 0-5.";
                return false;
            }

            if (!root.TryGetProperty("app", out var appProp) || appProp.ValueKind != JsonValueKind.String)
            {
                error = "Field 'app' wajib ada.";
                return false;
            }

            if (!root.TryGetProperty("title", out var titleProp) || titleProp.ValueKind != JsonValueKind.String)
            {
                error = "Field 'title' wajib ada.";
                return false;
            }

            if (!root.TryGetProperty("since", out var sinceProp)
                || sinceProp.ValueKind != JsonValueKind.String
                || !DateTimeOffset.TryParse(sinceProp.GetString(), out var since))
            {
                error = "Field 'since' wajib ada dan harus ISO 8601.";
                return false;
            }

            // agent_version opsional: hanya string yang dibaca; tipe lain
            // (angka, dsb.) diabaikan, bukan error.
            string? agentVersion = null;
            if (root.TryGetProperty("agent_version", out var versionProp)
                && versionProp.ValueKind == JsonValueKind.String)
            {
                agentVersion = SanitizeAgentVersion(versionProp.GetString());
            }

            // Field clock_* OPSIONAL: bila ada satu pun tapi tidak valid,
            // SEMUA field clock diabaikan (null) — bukan error: live state
            // tetap disimpan dan POST /live tetap 200.
            ClockOffset? clockOffset = null;
            if (HasAnyClockField(root)
                && TryParseClockOffset(clientId, root, out var parsedClock))
            {
                clockOffset = parsedClock;
            }

            liveState = new LiveState
            {
                ClientId = clientId,
                State = state,
                App = appProp.GetString() ?? string.Empty,
                Title = titleProp.GetString() ?? string.Empty,
                Since = since,
                UpdatedAt = DateTimeOffset.UtcNow,
                AgentVersion = agentVersion,
                ClockOffset = clockOffset,
            };
            return true;
        }
    }

    /// <summary>
    /// True bila body membawa satu pun field clock_*.
    /// </summary>
    internal static bool HasAnyClockField(JsonElement root) =>
        root.TryGetProperty("clock_offset_seconds", out _)
        || root.TryGetProperty("clock_last_client_time", out _)
        || root.TryGetProperty("clock_server_time", out _)
        || root.TryGetProperty("clock_threshold_seconds", out _)
        || root.TryGetProperty("clock_exceeds_threshold", out _)
        || root.TryGetProperty("clock_sync_status", out _);

    /// <summary>
    /// Parse keenam field clock_* dari root JSON yang sudah di-parse.
    /// False bila satu pun hilang / tipe salah / di luar batas — pemanggil
    /// lalu mengabaikan semua field clock. Batas: offset angka finite
    /// ±86400 detik; threshold int 1–3600; sync_status salah satu dari
    /// synced/ahead/behind/unknown; kedua waktu harus ISO 8601.
    /// </summary>
    internal static bool TryParseClockOffset(string clientId, JsonElement root, out ClockOffset? clockOffset)
    {
        clockOffset = null;

        if (!root.TryGetProperty("clock_offset_seconds", out var offsetProp)
            || offsetProp.ValueKind != JsonValueKind.Number
            || !offsetProp.TryGetDouble(out var offsetSeconds)
            || !double.IsFinite(offsetSeconds)
            || Math.Abs(offsetSeconds) > ClockThreshold.MaxOffsetSeconds)
        {
            return false;
        }

        if (!root.TryGetProperty("clock_last_client_time", out var clientTimeProp)
            || clientTimeProp.ValueKind != JsonValueKind.String
            || !DateTimeOffset.TryParse(clientTimeProp.GetString(), out var clientTime))
        {
            return false;
        }

        if (!root.TryGetProperty("clock_server_time", out var serverTimeProp)
            || serverTimeProp.ValueKind != JsonValueKind.String
            || !DateTimeOffset.TryParse(serverTimeProp.GetString(), out var serverTime))
        {
            return false;
        }

        if (!root.TryGetProperty("clock_threshold_seconds", out var thresholdProp)
            || thresholdProp.ValueKind != JsonValueKind.Number
            || !thresholdProp.TryGetInt32(out var thresholdSeconds)
            || !ClockThreshold.IsValid(thresholdSeconds))
        {
            return false;
        }

        if (!root.TryGetProperty("clock_exceeds_threshold", out var exceedsProp)
            || exceedsProp.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return false;
        }

        if (!root.TryGetProperty("clock_sync_status", out var statusProp)
            || statusProp.ValueKind != JsonValueKind.String
            || statusProp.GetString() is not ("synced" or "ahead" or "behind" or "unknown"))
        {
            return false;
        }

        clockOffset = new ClockOffset
        {
            ClientId = clientId,
            OffsetSeconds = offsetSeconds,
            ClientTime = clientTime,
            ServerTime = serverTime,
            ThresholdSeconds = thresholdSeconds,
            ExceedsThreshold = exceedsProp.GetBoolean(),
            SyncStatus = statusProp.GetString()!,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        return true;
    }

    /// <summary>
    /// Parse body config: {live_interval_ms (500-60000)}. False + pesan bila hilang / di luar batas.
    /// </summary>
    internal static bool TryParseConfigInterval(string body, out int intervalMs, out string? error)
    {
        intervalMs = 0;
        error = null;

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            error = "Body JSON tidak valid.";
            return false;
        }

        using (doc)
        {
            return TryParseConfigInterval(doc.RootElement, out intervalMs, out error);
        }
    }

    /// <summary>
    /// Parse interval dari root JSON yang sudah di-parse (dipakai
    /// SetGlobalConfigCoreAsync supaya body hanya di-parse sekali).
    /// </summary>
    internal static bool TryParseConfigInterval(JsonElement root, out int intervalMs, out string? error)
    {
        intervalMs = 0;
        error = null;

        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("live_interval_ms", out var prop)
            || prop.ValueKind != JsonValueKind.Number
            || !prop.TryGetInt32(out intervalMs))
        {
            error = "Field 'live_interval_ms' wajib ada dan harus angka.";
            return false;
        }

        if (!LiveIntervalConfig.IsValid(intervalMs))
        {
            error = $"live_interval_ms harus 500–60000 ms (diterima {intervalMs}).";
            return false;
        }

        return true;
    }
}
