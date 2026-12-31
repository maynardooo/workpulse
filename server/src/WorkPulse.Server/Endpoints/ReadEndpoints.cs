using WorkPulse.Server.Auth;
using WorkPulse.Server.Models;
using WorkPulse.Server.Services;
using WorkPulse.Server.Storage;

namespace WorkPulse.Server.Endpoints;

/// <summary>
/// Satu baris kesehatan endpoint untuk halaman PC &amp; Agent.
/// `AgentVersion` TIDAK PERNAH null: "tidak diketahui" bila client belum
/// pernah melaporkan versi lewat /live maupun discovery.
/// `ServiceStatus`: "Berjalan" bila sinyal segar menurut definisi online
/// ClientHealth (live ≤10 dtk ATAU upload ≤180 dtk), selain itu
/// "tidak diketahui" — tidak ada ambang baru.
/// `DataGap`: "lengkap" bila upload interval terakhir ≤180 dtk lalu
/// (UploadStaleSeconds — uploader mengirim tiap ~90 dtk, jadi 180 dtk =
/// dua kali interval yang diharapkan + toleransi), "ada jeda" bila lebih
/// tua, "tidak diketahui" bila client belum pernah mengunggah.
/// `LastSeen`: sinyal terbaru di antara live/upload/discovery.
/// </summary>
public sealed record AgentInfo(
    string ClientId,
    string? DisplayName,
    string? Hostname,
    string? LanIp,
    bool Enrolled,
    string AgentVersion,
    string? AgentVersionUpdatedAt,
    string ServiceStatus,
    string Status,
    string StatusReason,
    string? LastSeen,
    string? LastDataAt,
    string DataGap,
    bool UpdateAvailable,
    ClockOffset? Clock = null,
    int ClockThresholdSeconds = ClockThreshold.DefaultSeconds);

/// <summary>
/// Endpoint baca untuk dashboard: health, clients, latest, timeline.
/// Tidak butuh token di MVP (server Tailscale-only).
///
/// GET /clients dan GET /clients/discovered menambahkan `status` +
/// `status_reason` per client (lihat ClientHealthEvaluator): status
/// disimpulkan server dari 3 sinyal yang sudah ada (live, upload,
/// discovery), jadi dashboard tidak lagi menebak Online/Offline sendiri.
/// Field lama (`client_id`, `last_seen`, dst.) dipertahankan apa adanya.
///
/// GET /clients juga membawa `agent_version` + `agent_version_updated_at`
/// (null bila belum ada). GET /clients/agents + GET /clients/{id}/agent
/// adalah daftar/detail PC &amp; Agent (lihat AgentInfo).
/// </summary>
public sealed class ReadEndpoints
{
    private readonly SqliteStorage _sqliteStorage;
    private readonly JsonlStorage _jsonlStorage;
    private readonly TokenStore _tokenStore;
    private readonly LiveStateStore? _liveStateStore;
    private readonly UpdateManifestStore? _updateManifestStore;
    private readonly IServerTime _serverTime;
    private readonly PairingNameStore? _pairingNames;

    public ReadEndpoints(SqliteStorage sqliteStorage, JsonlStorage jsonlStorage, TokenStore tokenStore)
        : this(sqliteStorage, jsonlStorage, tokenStore, null)
    {
    }

    /// <summary>
    /// Konstruktor yang dipakai DI: LiveStateStore terdaftar sebagai singleton
    /// di Program.cs, jadi container otomatis memakai konstruktor ini (yang
    /// parameternya paling banyak dan semuanya bisa di-resolve) — TIDAK perlu
    /// ubah Program.cs. Tanpa LiveStateStore, status dihitung dari upload +
    /// discovery saja (live dianggap tidak ada). Tanpa UpdateManifestStore,
    /// `update_available` selalu false.
    /// </summary>
    public ReadEndpoints(SqliteStorage sqliteStorage, JsonlStorage jsonlStorage, TokenStore tokenStore, LiveStateStore? liveStateStore, UpdateManifestStore? updateManifestStore = null, IServerTime? serverTime = null, PairingNameStore? pairingNames = null)
    {
        _sqliteStorage = sqliteStorage;
        _jsonlStorage = jsonlStorage;
        _tokenStore = tokenStore;
        _liveStateStore = liveStateStore;
        _updateManifestStore = updateManifestStore;
        _serverTime = serverTime ?? new ServerTime(null);
        _pairingNames = pairingNames;
    }

    public IResult Health() => Results.Ok(new { status = "ok" });

    public IResult GetClients()
    {
        var clients = _sqliteStorage.GetClientsWithLastSeen();
        var discovered = _sqliteStorage.GetDiscoveredClients()
            .ToDictionary(r => r.ClientId, r => r.LastSeen, StringComparer.Ordinal);
        var displayNames = GetEffectiveDisplayNames();
        var agentVersions = _sqliteStorage.GetAgentVersions();
        var clockOffsets = _sqliteStorage.GetClockOffsets();
        var result = clients.Select(c =>
        {
            var uploadLastSeen = Parse(c.LastSeen);
            var discLastSeen = discovered.TryGetValue(c.ClientId, out var d) ? Parse(d) : null;
            var health = EvaluateHealth(
                c.ClientId,
                uploadLastSeen,
                discLastSeen,
                _tokenStore.IsKnownClient(c.ClientId));
            var version = agentVersions.TryGetValue(c.ClientId, out var v) ? v : ((string Version, string UpdatedAt)?)null;
            // Offset jam terakhir (null bila client belum pernah melapor
            // field clock_*): badge selisih jam di Daftar PC.
            var clock = clockOffsets.TryGetValue(c.ClientId, out var co) ? co : null;
            // last_seen = sinyal terbaru di antara live/upload/discovery
            // (sama seperti /clients/agents), supaya "Terakhir terlihat" di
            // halaman Detail benar untuk PC yang sedang live.
            DateTimeOffset? liveUpdatedAt = null;
            if (_liveStateStore is not null
                && _liveStateStore.TryGet(c.ClientId, out var state)
                && state is not null)
            {
                liveUpdatedAt = state.UpdatedAt;
            }
            var lastSeen = MaxTime(liveUpdatedAt, uploadLastSeen, discLastSeen);
            return new
            {
                client_id = c.ClientId,
                last_seen = lastSeen?.ToString("O") ?? c.LastSeen,
                display_name = displayNames.TryGetValue(c.ClientId, out var n) ? n : null,
                status = health.Status,
                status_reason = health.StatusReason,
                agent_version = version?.Version,
                agent_version_updated_at = version?.UpdatedAt,
                clock_offset_seconds = clock?.OffsetSeconds,
                clock_last_client_time = clock?.ClientTime.ToString("O"),
                clock_server_time = clock?.ServerTime.ToString("O"),
                clock_threshold_seconds = clock?.ThresholdSeconds,
                clock_exceeds_threshold = clock?.ExceedsThreshold,
                clock_sync_status = clock?.SyncStatus,
            };
        }).ToList();
        return Results.Ok(result);
    }

    /// <summary>
    /// Daftar PC &amp; Agent: semua client yang pernah mengunggah (terdaftar)
    /// DIGABUNG dengan semua client yang terlihat di discovery (termasuk yang
    /// belum terdaftar). Satu panggilan untuk halaman pc-agent.html (polling 2 dtk).
    /// </summary>
    public IResult GetAgents()
    {
        return Results.Ok(BuildAgentRows(DateTimeOffset.UtcNow).Select(ToJson).ToList());
    }

    /// <summary>
    /// Satu baris PC &amp; Agent. 404 bila client tidak dikenal dari sinyal
    /// mana pun (live, upload, discovery, maupun versi tersimpan).
    /// </summary>
    public IResult GetAgent(string clientId)
    {
        var row = BuildAgentRows(DateTimeOffset.UtcNow)
            .FirstOrDefault(r => string.Equals(r.ClientId, clientId, StringComparison.Ordinal));
        if (row is null)
        {
            return Results.NotFound(new { error = $"Belum ada data untuk client '{clientId}'." });
        }

        return Results.Ok(ToJson(row));
    }

    private static object ToJson(AgentInfo row) => new
    {
        client_id = row.ClientId,
        display_name = row.DisplayName,
        hostname = row.Hostname,
        lan_ip = row.LanIp,
        enrolled = row.Enrolled,
        agent_version = row.AgentVersion,
        agent_version_updated_at = row.AgentVersionUpdatedAt,
        service_status = row.ServiceStatus,
        status = row.Status,
        status_reason = row.StatusReason,
        last_seen = row.LastSeen,
        last_data_at = row.LastDataAt,
        data_gap = row.DataGap,
        update_available = row.UpdateAvailable,
        clock_offset_seconds = row.Clock?.OffsetSeconds,
        clock_last_client_time = row.Clock?.ClientTime.ToString("O"),
        clock_server_time = row.Clock?.ServerTime.ToString("O"),
        clock_threshold_seconds = row.Clock?.ThresholdSeconds ?? row.ClockThresholdSeconds,
        clock_exceeds_threshold = row.Clock?.ExceedsThreshold,
        clock_sync_status = row.Clock?.SyncStatus,
    };

    /// <summary>
    /// Nama tampil efektif: alias manual (client_display_names) menang;
    /// bila belum pernah di-rename, nama pairing (pairing-names.json)
    /// dipakai — PC yang pairing sebagai "PC-01" harus tampil "PC-01",
    /// bukan "PC belum bernama" (bug trial bersih rc1).
    /// </summary>
    private Dictionary<string, string> GetEffectiveDisplayNames()
    {
        var names = _sqliteStorage.GetDisplayNames();
        if (_pairingNames is not null)
        {
            foreach (var (pcName, clientId) in _pairingNames.ListNames())
            {
                if (!names.ContainsKey(clientId))
                {
                    names[clientId] = pcName;
                }
            }
        }

        return names;
    }

    /// <summary>
    /// Bangun semua baris PC &amp; Agent dari 3 sinyal + versi tersimpan.
    /// Client yang hanya ada di satu sumber tetap muncul (gabungan luar).
    /// </summary>
    private List<AgentInfo> BuildAgentRows(DateTimeOffset now)
    {
        var uploads = _sqliteStorage.GetClientsWithLastSeen()
            .ToDictionary(c => c.ClientId, c => c.LastSeen, StringComparer.Ordinal);
        var discovered = _sqliteStorage.GetDiscoveredClients()
            .ToDictionary(r => r.ClientId, r => r, StringComparer.Ordinal);
        var displayNames = GetEffectiveDisplayNames();
        var agentVersions = _sqliteStorage.GetAgentVersions();
        var clockOffsets = _sqliteStorage.GetClockOffsets();
        var clockThreshold = ClockThreshold.ParseOrDefault(
            _sqliteStorage.GetProductivitySetting(ClockThreshold.SettingKey));

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in uploads.Keys)
        {
            ids.Add(id);
        }

        foreach (var id in discovered.Keys)
        {
            ids.Add(id);
        }

        // Versi tersimpan selalu ikut: client yang pernah melapor versi
        // tetap muncul di daftar walau live-nya hilang setelah restart.
        foreach (var id in agentVersions.Keys)
        {
            ids.Add(id);
        }

        var rows = new List<AgentInfo>();
        foreach (var id in ids)
        {
            DateTimeOffset? liveUpdatedAt = null;
            if (_liveStateStore is not null
                && _liveStateStore.TryGet(id, out var state)
                && state is not null)
            {
                liveUpdatedAt = state.UpdatedAt;
            }

            var uploadLastSeen = uploads.TryGetValue(id, out var u) ? Parse(u) : null;
            var disc = discovered.TryGetValue(id, out var d) ? d : (ValueTuple<string, string, string, string, string, string>?)null;
            var stored = agentVersions.TryGetValue(id, out var v) ? v : ((string Version, string UpdatedAt)?)null;

            rows.Add(BuildAgentRow(
                id,
                new ClientHealthSignals(liveUpdatedAt, uploadLastSeen, disc is null ? null : Parse(disc.Value.Item6), _tokenStore.IsKnownClient(id)),
                stored?.Version,
                stored?.UpdatedAt,
                disc?.Item4,
                displayNames.TryGetValue(id, out var n) ? n : null,
                disc?.Item2,
                disc?.Item3,
                now,
                _updateManifestStore?.Manifest?.Version,
                clockOffsets.TryGetValue(id, out var co) ? co : null,
                clockThreshold));
        }

        // Yang paling baru melapor di atas.
        rows.Sort((a, b) => string.CompareOrdinal(b.LastSeen, a.LastSeen));
        return rows;
    }

    /// <summary>
    /// Bangun satu baris PC &amp; Agent dari sinyal mentah. Murni (tidak
    /// membaca DB/store): `now` di-inject supaya tes deterministik.
    /// Versi: versi /live tersimpan dulu, lalu versi discovery, lalu
    /// "tidak diketahui". `agent_version_updated_at` mengikuti sumber
    /// versi yang dipakai (updated_at tabel, atau last_seen discovery).
    /// `latestAgentVersion` (Fase 3.3, opsional): versi manifest terbaru —
    /// `update_available` true hanya bila versi yang ditampilkan dikenal
    /// dan lebih lama dari itu; versi "tidak diketahui" → false.
    /// </summary>
    internal static AgentInfo BuildAgentRow(
        string clientId,
        ClientHealthSignals signals,
        string? storedAgentVersion,
        string? storedAgentVersionUpdatedAt,
        string? discoveryVersion,
        string? displayName,
        string? hostname,
        string? lanIp,
        DateTimeOffset now,
        string? latestAgentVersion = null,
        ClockOffset? clock = null,
        int clockThresholdSeconds = ClockThreshold.DefaultSeconds)
    {
        var health = ClientHealthEvaluator.Evaluate(signals, now);

        var serviceStatus = health.Status == ClientHealthEvaluator.Online
            ? "Berjalan"
            : "tidak diketahui";

        string agentVersion;
        string? agentVersionUpdatedAt;
        if (storedAgentVersion is not null)
        {
            agentVersion = storedAgentVersion;
            agentVersionUpdatedAt = storedAgentVersionUpdatedAt;
        }
        else if (discoveryVersion is not null)
        {
            agentVersion = discoveryVersion;
            agentVersionUpdatedAt = signals.DiscoveryLastSeen?.ToString("O");
        }
        else
        {
            agentVersion = "tidak diketahui";
            agentVersionUpdatedAt = null;
        }

        var lastSeen = MaxTime(signals.LiveUpdatedAt, signals.UploadLastSeen, signals.DiscoveryLastSeen);

        string dataGap;
        if (signals.UploadLastSeen is null)
        {
            dataGap = "tidak diketahui";
        }
        else if ((now - signals.UploadLastSeen.Value).TotalSeconds <= ClientHealthThresholds.UploadStaleSeconds)
        {
            dataGap = "lengkap";
        }
        else
        {
            dataGap = "ada jeda";
        }

        return new AgentInfo(
            clientId,
            displayName,
            hostname,
            lanIp,
            signals.Enrolled,
            agentVersion,
            agentVersionUpdatedAt,
            serviceStatus,
            health.Status,
            health.StatusReason,
            lastSeen?.ToString("O"),
            signals.UploadLastSeen?.ToString("O"),
            dataGap,
            // Fase 3.3: penanda update di halaman PC & Agent — hanya bila
            // versi yang ditampilkan dikenal dan lebih lama dari manifest.
            latestAgentVersion is not null
                && agentVersion != "tidak diketahui"
                && UpdateManifestStore.IsNewerThan(latestAgentVersion, agentVersion),
            clock,
            clockThresholdSeconds);
    }

    private static DateTimeOffset? MaxTime(params DateTimeOffset?[] times)
    {
        DateTimeOffset? max = null;
        foreach (var t in times)
        {
            if (t.HasValue && (!max.HasValue || t.Value > max.Value))
            {
                max = t;
            }
        }

        return max;
    }

    /// <summary>
    /// Client yang terdeteksi lewat discovery LAN (sudah/belum terdaftar).
    /// `enrolled` true kalau client_id ada di tokens.json.
    /// </summary>
    public IResult GetDiscovered()
    {
        var uploads = _sqliteStorage.GetClientsWithLastSeen()
            .ToDictionary(c => c.ClientId, c => c.LastSeen, StringComparer.Ordinal);
        var displayNames = GetEffectiveDisplayNames();
        var rows = _sqliteStorage.GetDiscoveredClients();
        var result = rows.Select(r =>
        {
            var enrolled = _tokenStore.IsKnownClient(r.ClientId);
            var health = EvaluateHealth(
                r.ClientId,
                uploads.TryGetValue(r.ClientId, out var u) ? Parse(u) : null,
                Parse(r.LastSeen),
                enrolled);
            return new
            {
                client_id = r.ClientId,
                hostname = r.Hostname,
                display_name = displayNames.TryGetValue(r.ClientId, out var n) ? n : null,
                lan_ip = r.LanIp,
                version = r.Version,
                first_seen = r.FirstSeen,
                last_seen = r.LastSeen,
                enrolled,
                status = health.Status,
                status_reason = health.StatusReason,
            };
        }).ToList();
        return Results.Ok(result);
    }

    public IResult GetLatest(string clientId)
    {
        return GetLatestAt(clientId, _serverTime.Today(DateTimeOffset.UtcNow));
    }

    /// <summary>
    /// GetLatest dengan tanggal eksplisit (seam S6: tes memanggil ini dengan
    /// tanggal WIB tertentu tanpa bergantung pada jam dinding).
    /// </summary>
    internal IResult GetLatestAt(string clientId, DateOnly today)
    {
        var todayStr = today.ToString("yyyy-MM-dd");
        var latest = _sqliteStorage.GetLatestToday(clientId, todayStr);
        if (latest is null)
        {
            return Results.NotFound(new { error = $"Belum ada baris untuk client '{clientId}' pada hari {todayStr}." });
        }
        return Results.Ok(latest);
    }

    public IResult GetTimeline(string clientId, string? date)
    {
        if (string.IsNullOrEmpty(date) || !DateOnly.TryParseExact(date, "yyyy-MM-dd", out _))
        {
            return Results.BadRequest(new { error = $"Format tanggal '{date}' tidak valid. Gunakan YYYY-MM-DD." });
        }

        var timeline = _sqliteStorage.GetTimeline(clientId, date);
        return Results.Ok(timeline);
    }

    private ClientHealth EvaluateHealth(string clientId, DateTimeOffset? uploadLastSeen, DateTimeOffset? discoveryLastSeen, bool enrolled)
    {
        DateTimeOffset? liveUpdatedAt = null;
        if (_liveStateStore is not null
            && _liveStateStore.TryGet(clientId, out var state)
            && state is not null)
        {
            liveUpdatedAt = state.UpdatedAt;
        }

        return ClientHealthEvaluator.Evaluate(
            new ClientHealthSignals(liveUpdatedAt, uploadLastSeen, discoveryLastSeen, enrolled),
            DateTimeOffset.UtcNow);
    }

    private static DateTimeOffset? Parse(string value)
        => DateTimeOffset.TryParse(value, out var parsed) ? parsed : null;
}
