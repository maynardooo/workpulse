using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WorkPulse.Core.Update;
using WorkPulse.Service.Agent;
using WorkPulse.Service.Configuration;
using WorkPulse.Service.LiveState;
using WorkPulse.Service.Session;
using WorkPulse.Service.Uploader;

namespace WorkPulse.Service.Update;

/// <summary>
/// Update Agent dari server (pull, Fase 3.3): menukar file Agent sementara
/// Service tetap hidup, dengan verifikasi SHA-256 sebelum penukaran dan
/// rollback otomatis bila Agent baru gagal start/heartbeat.
///
/// Pemicu: field <c>update</c> di GET /clients/{id}/config, diteruskan
/// <see cref="LiveStateReporter"/> lewat event ke
/// <see cref="NotifyUpdateAvailable"/> — service ini TIDAK mem-poll config
/// sendiri dan TIDAK menyentuh jalur upload (<c>UploaderWorker</c>).
///
/// Urutan langkah (§6.4): (1) bandingkan versi file Agent lokal vs manifest,
/// tolak bila <c>min_service_version</c> tidak terpenuhi (WP-UPD-005);
/// (2) unduh paket dengan batas ukuran; (3) verifikasi SHA-256 — tidak cocok
/// → tolak total, tanpa penukaran file (WP-UPD-002); (4) backup Agent lama +
/// <c>backup.json</c> — gagal = batal (WP-UPD-003); (5) unregister watchdog
/// DULU lalu stop Agent — gagal = batal + pulihkan (WP-UPD-004);
/// (6) tukar file lewat staging + <c>old\</c> (gagal di tengah → kembalikan);
/// (7) start Agent baru lewat jalur normal + daftarkan ke watchdog dengan
/// RestartCount nol; (8) tunggu heartbeat maks. <c>VerifyTimeoutSeconds</c> —
/// berhasil → log WP-UPD-001, gagal → rollback otomatis (WP-UPD-006).
///
/// Satu pemeriksaan unduh per versi per proses Service: versi yang pernah
/// gagal tidak dicoba lagi sampai Service restart atau manifest berubah
/// (SHA-256 berbeda).
///
/// Kode error dicatat ke log dengan pola yang sama seperti kode lain di
/// Service (mis. "… (WP-SRVC-001)"): kode dicantumkan di akhir pesan log.
/// </summary>
public sealed class ClientUpdateService : IDisposable
{
    private const long SizeToleranceBytes = 1024 * 1024; // 1 MB di atas size_bytes
    // Batas mutlak paket selaras cap upload server (100 MB) + toleransi.
    private const long MaxPackageBytes = 100L * 1024 * 1024 + SizeToleranceBytes;
    private const string PackageFileName = "WorkPulseAgent.zip";
    private const string ExtractedDirName = "extracted";
    private const string OldDirName = "old";
    private const string BackupFileName = "backup.json";
    private const string AgentExeFileName = "WorkPulseAgent.exe";

    /// <summary>Versi assembly Service ini (dipakai untuk cek min_service_version).</summary>
    internal static Version ServiceVersion { get; } =
        typeof(ClientUpdateService).Assembly.GetName().Version ?? new Version(0, 0, 0, 0);

    private readonly UpdateOptions _options;
    private readonly ServiceOptions _serviceOptions;
    private readonly UploaderOptions _uploaderOptions;
    private readonly ITokenStore _tokenStore;
    private readonly IAgentLauncher _launcher;
    private readonly IAgentWatchdog _watchdog;
    private readonly ISessionTracker _sessionTracker;
    private readonly ILogger<ClientUpdateService> _logger;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly Func<string, string?> _localAgentVersionReader;
    private readonly Func<bool> _isSupportedPlatform;
    private readonly TimeSpan _verifyPollInterval;

    private readonly object _lock = new();

    /// <summary>Seam tes saja: kunci uji menggantikan kunci terpin.</summary>
    internal static IReadOnlyDictionary<string, string>? TestPublicKeysOverride;
    private UpdateInfo? _pending;
    private bool _updateRunning;

    /// <summary>
    /// Versi yang sudah dicoba-gagal di proses Service ini, beserta SHA-256
    /// manifest saat gagal — bila manifest berubah (sha berbeda) boleh dicoba lagi.
    /// </summary>
    private readonly Dictionary<string, string> _failedVersions = new(StringComparer.Ordinal);

    public ClientUpdateService(
        IOptions<UpdateOptions> updateOptions,
        IOptions<ServiceOptions> serviceOptions,
        IOptions<UploaderOptions> uploaderOptions,
        ITokenStore tokenStore,
        IAgentLauncher launcher,
        IAgentWatchdog watchdog,
        ISessionTracker sessionTracker,
        ILogger<ClientUpdateService> logger,
        LiveStateReporter? reporter = null,
        HttpClient? httpClient = null,
        Func<string, string?>? localAgentVersionReader = null,
        Func<bool>? platformCheck = null,
        TimeSpan? verifyPollInterval = null)
    {
        _options = updateOptions?.Value ?? throw new ArgumentNullException(nameof(updateOptions));
        _serviceOptions = serviceOptions?.Value ?? throw new ArgumentNullException(nameof(serviceOptions));
        _uploaderOptions = uploaderOptions?.Value ?? throw new ArgumentNullException(nameof(uploaderOptions));
        _tokenStore = tokenStore ?? throw new ArgumentNullException(nameof(tokenStore));
        _launcher = launcher ?? throw new ArgumentNullException(nameof(launcher));
        _watchdog = watchdog ?? throw new ArgumentNullException(nameof(watchdog));
        _sessionTracker = sessionTracker ?? throw new ArgumentNullException(nameof(sessionTracker));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        _ownsHttpClient = httpClient is null;
        // HttpClient khusus unduhan: timeout panjang (paket puluhan MB),
        // terpisah dari HttpClient uploader/live (30 detik) supaya tidak
        // saling memengaruhi.
        // Redirect tidak diikuti: endpoint paket menjawab berkas langsung;
        // mengikuti redirect bisa mengirim Bearer token ke host lain.
        _httpClient = httpClient ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromMinutes(15),
        };
        _localAgentVersionReader = localAgentVersionReader ?? ReadLocalAgentVersion;
        // Produksi: hanya Windows (peluncuran Agent via CreateProcessAsUser).
        // Tes di Linux menginjeksi () => true.
        _isSupportedPlatform = platformCheck ?? OperatingSystem.IsWindows;
        _verifyPollInterval = verifyPollInterval ?? TimeSpan.FromSeconds(1);

        // Langganan penanda update dari reporter (reporter tidak bergantung
        // balik ke service ini — tidak ada siklus DI).
        if (reporter is not null)
        {
            reporter.UpdateAvailable += (_, info) => NotifyUpdateAvailable(info);
        }
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    /// <summary>
    /// Terima penanda "update available" dari <see cref="LiveStateReporter"/>.
    /// Hanya mengantrekan; tidak mengunduh apa pun di sini. Penanda untuk
    /// versi yang sudah dicoba-gagal (sha sama) diabaikan.
    /// </summary>
    public void NotifyUpdateAvailable(UpdateInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);

        lock (_lock)
        {
            if (!_options.Enabled)
            {
                return;
            }

            if (_failedVersions.TryGetValue(info.Version, out var failedSha)
                && string.Equals(failedSha, info.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogDebug(
                    "Update Agent {Version} sudah pernah gagal di proses Service ini (sha sama); diabaikan sampai manifest berubah.",
                    info.Version);
                return;
            }

            if (_pending is not null
                && string.Equals(_pending.Version, info.Version, StringComparison.Ordinal)
                && string.Equals(_pending.Sha256, info.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                return; // sudah antre
            }

            _pending = info;
            _logger.LogInformation(
                "Update Agent tersedia: versi {Version} (sha {Sha}).",
                info.Version, info.Sha256);
        }
    }

    /// <summary>
    /// Jalankan update yang sedang antre, bila ada. Dipanggil berkala oleh
    /// <see cref="UpdateWorker"/>. True bila update selesai dan Agent baru
    /// terverifikasi; false bila tidak ada yang antre / update gagal /
    /// dibatalkan. Tidak pernah throw (kecuali cancellation).
    /// </summary>
    public async Task<bool> CheckPendingUpdateAsync(CancellationToken cancellationToken = default)
    {
        UpdateInfo? pending;
        lock (_lock)
        {
            if (!_options.Enabled || _updateRunning || _pending is null)
            {
                return false;
            }

            pending = _pending;
            _pending = null;
            _updateRunning = true;
        }

        try
        {
            return await UpdateAsync(pending, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Update Agent {Version} gagal tak terduga.", pending.Version);
            MarkFailed(pending);
            return false;
        }
        finally
        {
            lock (_lock)
            {
                _updateRunning = false;
            }
        }
    }

    private async Task<bool> UpdateAsync(UpdateInfo info, CancellationToken ct)
    {
        if (!_isSupportedPlatform())
        {
            _logger.LogWarning("Update Agent hanya jalan di Windows; dilewati di OS ini.");
            return false;
        }

        if (!IsConfigured())
        {
            _logger.LogWarning("Update Agent {Version} dilewati: client belum terdaftar (ServerBaseUrl/ClientId kosong).", info.Version);
            return false;
        }

        var agentDir = GetAgentDirectory();
        if (agentDir is null)
        {
            _logger.LogWarning("Update Agent {Version} dibatalkan: AgentExePath tidak dikonfigurasi.", info.Version);
            return false;
        }

        // (1) Bandingkan versi file Agent lokal vs manifest.
        var localVersion = _localAgentVersionReader(_serviceOptions.AgentExePath);
        if (localVersion is null)
        {
            _logger.LogWarning(
                "Update Agent {Version} dibatalkan: versi file Agent lokal tidak bisa dibaca ({Exe}).",
                info.Version, _serviceOptions.AgentExePath);
            return false;
        }

        if (!Version.TryParse(info.Version, out var remoteVersion))
        {
            _logger.LogWarning("Update Agent dibatalkan: versi manifest tidak bisa diparse: {Version}.", info.Version);
            MarkFailed(info);
            return false;
        }

        if (!Version.TryParse(localVersion, out var local))
        {
            _logger.LogWarning("Update Agent {Version} dibatalkan: versi Agent lokal tidak bisa diparse: {Local}.", info.Version, localVersion);
            return false;
        }

        if (info.Kind == "rollback" ? local <= remoteVersion : local >= remoteVersion)
        {
            _logger.LogInformation("Update Agent {Version} tidak diperlukan: Agent lokal sudah {Local}.", info.Version, localVersion);
            return false;
        }

        if (info.MinServiceVersion is not null)
        {
            if (!Version.TryParse(info.MinServiceVersion, out var minService))
            {
                _logger.LogWarning("Update Agent {Version} ditolak: min_service_version tidak bisa diparse: {Min}.", info.Version, info.MinServiceVersion);
                MarkFailed(info);
                return false;
            }

            if (ServiceVersion < minService)
            {
                _logger.LogError(
                    "Update Agent {Version} ditolak: butuh Service minimal {MinService}, Service lokal {Service} (WP-UPD-005).",
                    info.Version, info.MinServiceVersion, ServiceVersion);
                MarkFailed(info);
                return false;
            }
        }

        // (2) Unduh paket.
        var versionDir = Path.Combine(ResolveUpdatesDirectory(), info.Version);
        string? packagePath;
        try
        {
            Directory.CreateDirectory(versionDir);
            packagePath = await DownloadPackageAsync(info, versionDir, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Update Agent {Version} gagal: unduhan paket gagal.", info.Version);
            MarkFailed(info);
            return false;
        }

        if (packagePath is null)
        {
            MarkFailed(info);
            return false;
        }

        // (3) Verifikasi SHA-256 — HARUS cocok, tanpa fallback.
        string actualHash;
        try
        {
            actualHash = ComputeSha256Hex(packagePath);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Update Agent {Version} gagal: hash paket tidak bisa dihitung.", info.Version);
            DeleteQuietly(packagePath);
            MarkFailed(info);
            return false;
        }

        if (!string.Equals(actualHash, info.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogError(
                "Update Agent {Version} ditolak: SHA-256 paket tidak cocok (WP-UPD-002). Unduhan dihapus; tidak ada file ditukar, Agent lama tetap jalan.",
                info.Version);
            DeleteQuietly(packagePath);
            MarkFailed(info);
            return false;
        }

        // (3b) Verifikasi tanda tangan ECDSA terhadap kunci terpin +
        // sequence anti-replay. Server/manifest hanya kurir (WP-UPD-012).
        var signed = SignedUpdatePackage.Verify(packagePath, TestPublicKeysOverride ?? SignedUpdatePackage.PinnedPublicKeys);
        if (!signed.Ok || signed.Payload is null
            || signed.Payload.Version != info.Version
            || signed.Payload.Kind != info.Kind
            || (info.Sequence > 0 && signed.Payload.Sequence != info.Sequence)
            || signed.Payload.Sequence <= ReadInstalledSequence())
        {
            _logger.LogError(
                "Update Agent {Version} ditolak: tanda tangan paket tidak valid (WP-UPD-012). Paket dihapus; Agent lama tetap jalan.",
                info.Version);
            DeleteQuietly(packagePath);
            MarkFailed(info);
            return false;
        }
        var signedPayload = signed.Payload;
        if (signedPayload.MinServiceVersion is not null
            && Version.TryParse(signedPayload.MinServiceVersion, out var signedMin)
            && ServiceVersion < signedMin)
        {
            _logger.LogError("Update Agent {Version} ditolak: butuh Service minimal {Min} (WP-UPD-005).", info.Version, signedPayload.MinServiceVersion);
            DeleteQuietly(packagePath);
            MarkFailed(info);
            return false;
        }

        // (4) Backup Agent lama — prasyarat penukaran.
        string backupDir;
        try
        {
            backupDir = CreateBackup(agentDir, localVersion);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Update Agent {Version} dibatalkan: backup Agent lama gagal (WP-UPD-003).", info.Version);
            DeleteQuietly(packagePath);
            MarkFailed(info);
            return false;
        }

        var tracked = _watchdog.GetTrackedProcesses().Values.ToList();
        var hasAgents = tracked.Count > 0;

        // (5) Hentikan Agent lama — unregister watchdog DULU supaya watchdog
        // tidak me-restart Agent lama di tengah penukaran.
        List<int> stoppedSessionIds = new();
        if (hasAgents)
        {
            var stopFailed = false;
            foreach (var proc in tracked)
            {
                try
                {
                    await _watchdog.UnregisterAsync(proc.ProcessId, ct).ConfigureAwait(false);
                    var stoppedOk = await _launcher.StopAgentAsync(proc, ct).ConfigureAwait(false);
                    if (!stoppedOk && _launcher.IsProcessAlive(proc))
                    {
                        throw new InvalidOperationException($"Agent PID {proc.ProcessId} masih hidup setelah StopAgentAsync.");
                    }

                    stoppedSessionIds.Add(proc.SessionId);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogError(
                        ex,
                        "Update Agent {Version} dibatalkan: Agent lama (PID {Pid}) gagal dihentikan (WP-UPD-004). Agent lama tetap jalan dengan file lama.",
                        info.Version, proc.ProcessId);
                    stopFailed = true;
                    break;
                }
            }

            if (stopFailed)
            {
                await RestoreRunningAgentsAsync(tracked, stoppedSessionIds, ct).ConfigureAwait(false);
                DeleteQuietly(packagePath);
                MarkFailed(info);
                return false;
            }
        }

        // (6) Tukar file lewat staging + old\ (hampir-atomik: rename direktori).
        var extractedDir = Path.Combine(versionDir, ExtractedDirName);
        var oldDir = Path.Combine(versionDir, OldDirName);
        try
        {
            if (Directory.Exists(extractedDir))
            {
                Directory.Delete(extractedDir, recursive: true);
            }

            ZipFile.ExtractToDirectory(packagePath, extractedDir);
            DeleteDirectoryQuietly(Path.Combine(extractedDir, "META-INF"));
            if (!File.Exists(Path.Combine(extractedDir, AgentExeFileName)))
            {
                throw new InvalidDataException($"Paket update tidak berisi {AgentExeFileName}.");
            }

            if (Directory.Exists(oldDir))
            {
                Directory.Delete(oldDir, recursive: true);
            }

            Directory.Move(agentDir, oldDir);
            try
            {
                Directory.Move(extractedDir, agentDir);
            }
            catch
            {
                // Gagal di tengah penukaran → kembalikan dari old\.
                Directory.Move(oldDir, agentDir);
                throw;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Update Agent {Version} dibatalkan: penukaran file gagal; Agent lama dipulihkan.", info.Version);
            await RestoreRunningAgentsAsync(tracked, stoppedSessionIds, ct).ConfigureAwait(false);
            DeleteQuietly(packagePath);
            MarkFailed(info);
            return false;
        }

        if (!hasAgents)
        {
            // Tidak ada Agent aktif (tidak ada sesi) — file sudah ditukar;
            // tidak ada heartbeat yang bisa diverifikasi; sesi berikutnya
            // akan meluncurkan Agent baru lewat jalur normal.
            DeleteDirectoryQuietly(oldDir);
            DeleteQuietly(packagePath);
            WriteInstalledSequence(signedPayload.Sequence);
            _logger.LogInformation(
                "Update Agent berhasil (WP-UPD-001): {OldVersion} → {NewVersion} (tidak ada Agent aktif saat update; verifikasi heartbeat dilewati).",
                localVersion, info.Version);
            return true;
        }

        // (7) Start Agent baru lewat jalur normal + daftarkan ke watchdog
        // (RestartCount nol — AgentProcessInfo.Create + RegisterAsync).
        var newAgents = new List<AgentProcessInfo>();
        var launchFailed = false;
        foreach (var proc in tracked)
        {
            try
            {
                newAgents.Add(await LaunchAndRegisterAsync(proc.SessionId, ct).ConfigureAwait(false));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Update Agent {Version}: Agent baru gagal diluncurkan untuk sesi {SessionId}.",
                    info.Version, proc.SessionId);
                launchFailed = true;
                break;
            }
        }

        if (launchFailed)
        {
            await RollbackAsync(info, localVersion, backupDir, tracked, newAgents, "Agent baru gagal diluncurkan", ct).ConfigureAwait(false);
            DeleteDirectoryQuietly(oldDir);
            DeleteQuietly(packagePath);
            return false;
        }

        // (8) Verifikasi heartbeat Agent baru.
        var verified = await WaitForHeartbeatsAsync(newAgents, ct).ConfigureAwait(false);
        if (verified)
        {
            DeleteDirectoryQuietly(oldDir);
            DeleteQuietly(packagePath);
            WriteInstalledSequence(signedPayload.Sequence);
            _logger.LogInformation(
                "Update Agent berhasil (WP-UPD-001): {OldVersion} → {NewVersion}. Backup tersimpan di {BackupDir}.",
                localVersion, info.Version, backupDir);
            return true;
        }

        await RollbackAsync(info, localVersion, backupDir, tracked, newAgents, "Agent baru tidak mengirim heartbeat dalam batas waktu", ct).ConfigureAwait(false);
        DeleteDirectoryQuietly(oldDir);
        DeleteQuietly(packagePath);
        return false;
    }

    /// <summary>
    /// Rollback otomatis (§6.5): stop Agent baru → kembalikan isi Agent\
    /// dari backup → luncurkan ulang Agent lama → verifikasi heartbeat.
    /// </summary>
    private async Task RollbackAsync(
        UpdateInfo info,
        string oldVersion,
        string backupDir,
        IReadOnlyList<AgentProcessInfo> oldTracked,
        IReadOnlyList<AgentProcessInfo> newAgents,
        string reason,
        CancellationToken ct)
    {
        _logger.LogError(
            "Update Agent {Version} gagal ({Reason}) → rollback otomatis ke {OldVersion} (WP-UPD-006).",
            info.Version, reason, oldVersion);

        foreach (var agent in newAgents)
        {
            try
            {
                await _watchdog.UnregisterAsync(agent.ProcessId, ct).ConfigureAwait(false);
                await _launcher.StopAgentAsync(agent, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Rollback: gagal menghentikan Agent baru PID {Pid}.", agent.ProcessId);
            }
        }

        var agentDir = GetAgentDirectory();
        try
        {
            if (agentDir is not null)
            {
                if (Directory.Exists(agentDir))
                {
                    Directory.Delete(agentDir, recursive: true);
                }

                CopyDirectoryExcluding(backupDir, agentDir, BackupFileName);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Rollback: gagal mengembalikan file Agent lama dari backup {BackupDir}.", backupDir);
        }

        var restored = new List<AgentProcessInfo>();
        foreach (var proc in oldTracked)
        {
            try
            {
                restored.Add(await LaunchAndRegisterAsync(proc.SessionId, ct).ConfigureAwait(false));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Rollback: gagal meluncurkan ulang Agent lama sesi {SessionId}.", proc.SessionId);
            }
        }

        var verified = restored.Count > 0
            && await WaitForHeartbeatsAsync(restored, ct).ConfigureAwait(false);
        if (verified)
        {
            _logger.LogInformation(
                "Rollback selesai: Agent lama {OldVersion} kembali berjalan + heartbeat masuk.",
                oldVersion);
        }
        else
        {
            _logger.LogError(
                "Rollback: Agent lama {OldVersion} belum terverifikasi heartbeat-nya; watchdog tetap mengawasi dan akan me-restart bila perlu.",
                oldVersion);
        }

        MarkFailed(info);
    }

    /// <summary>
    /// Pulihkan keadaan setelah pembatalan di langkah stop/swap: sesi yang
    /// Agent-nya sudah berhenti diluncurkan ulang; Agent yang masih hidup
    /// tapi sempat di-unregister didaftarkan ulang ke watchdog.
    /// </summary>
    private async Task RestoreRunningAgentsAsync(
        IReadOnlyList<AgentProcessInfo> tracked,
        IReadOnlyCollection<int> stoppedSessionIds,
        CancellationToken ct)
    {
        foreach (var proc in tracked)
        {
            try
            {
                if (stoppedSessionIds.Contains(proc.SessionId))
                {
                    await LaunchAndRegisterAsync(proc.SessionId, ct).ConfigureAwait(false);
                }
                else if (!_watchdog.GetTrackedProcesses().ContainsKey(proc.ProcessId)
                    && _launcher.IsProcessAlive(proc))
                {
                    var session = await _sessionTracker.GetSessionAsync(proc.SessionId, ct).ConfigureAwait(false);
                    if (session is not null)
                    {
                        await _watchdog.RegisterAsync(
                            proc, session,
                            (s, token) => LaunchWithFreshSessionAsync(s.SessionId, token),
                            ct).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Update Agent: gagal memulihkan Agent sesi {SessionId} setelah pembatalan.", proc.SessionId);
            }
        }
    }

    /// <summary>
    /// Luncurkan Agent untuk satu sesi lewat jalur normal: sesi segar dari
    /// tracker (token user segar — pola yang sama seperti
    /// WorkPulseWorker.LaunchAgentWithFreshSessionAsync) + daftarkan ke
    /// watchdog dengan fungsi relaunch yang juga memakai sesi segar.
    /// </summary>
    private async Task<AgentProcessInfo> LaunchAndRegisterAsync(int sessionId, CancellationToken ct)
    {
        var session = await _sessionTracker.GetSessionAsync(sessionId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Sesi {sessionId} tidak lagi dikenal; tidak bisa meluncurkan Agent.");
        var info = await _launcher.LaunchAgentAsync(session, ct).ConfigureAwait(false);
        await _watchdog.RegisterAsync(
            info, session,
            (s, token) => LaunchWithFreshSessionAsync(s.SessionId, token),
            ct).ConfigureAwait(false);
        return info;
    }

    private async Task<AgentProcessInfo> LaunchWithFreshSessionAsync(int sessionId, CancellationToken ct)
    {
        var fresh = await _sessionTracker.GetSessionAsync(sessionId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Sesi {sessionId} tidak lagi dikenal; tidak bisa me-restart Agent.");
        return await _launcher.LaunchAgentAsync(fresh, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Tunggu heartbeat dari semua Agent: berhasil bila tiap proses masih
    /// hidup DAN heartbeat terakhirnya lebih baru dari benih saat registrasi
    /// (watchdog membenihi heartbeat = waktu registrasi, jadi benih saja
    /// tidak dihitung sebagai bukti). False bila ada proses yang keluar
    /// atau batas waktu habis.
    /// </summary>
    private async Task<bool> WaitForHeartbeatsAsync(IReadOnlyList<AgentProcessInfo> agents, CancellationToken ct)
    {
        if (agents.Count == 0)
        {
            return true;
        }

        var seeds = agents.ToDictionary(a => a.ProcessId, a => _watchdog.GetLastHeartbeat(a.ProcessId));
        var pending = new HashSet<int>(agents.Select(a => a.ProcessId));
        var deadline = DateTimeOffset.UtcNow.AddSeconds(_options.VerifyTimeoutSeconds);

        bool CheckOnce()
        {
            foreach (var agent in agents)
            {
                if (!pending.Contains(agent.ProcessId))
                {
                    continue;
                }

                if (!_launcher.IsProcessAlive(agent))
                {
                    _logger.LogWarning("Update Agent: Agent baru PID {Pid} sudah keluar sebelum heartbeat.", agent.ProcessId);
                    return false;
                }

                var last = _watchdog.GetLastHeartbeat(agent.ProcessId);
                var seed = seeds[agent.ProcessId];
                if (last.HasValue && (!seed.HasValue || last.Value > seed.Value))
                {
                    pending.Remove(agent.ProcessId);
                }
            }

            return pending.Count == 0;
        }

        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (CheckOnce())
            {
                return true;
            }

            try
            {
                await Task.Delay(_verifyPollInterval, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
        }

        return CheckOnce();
    }

    internal static bool TryResolvePackageUrl(Uri baseUri, string? url, out Uri resolved)
    {
        resolved = baseUri;
        if (string.IsNullOrWhiteSpace(url)
            || url.Contains('\\')
            || !url.StartsWith("/client/updates/package/", StringComparison.Ordinal)
            || url.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        if (!Uri.TryCreate(baseUri, url, out var candidate)
            || !string.Equals(candidate.Scheme, baseUri.Scheme, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(candidate.Host, baseUri.Host, StringComparison.OrdinalIgnoreCase)
            || candidate.Port != baseUri.Port)
        {
            return false;
        }

        resolved = candidate;
        return true;
    }

    /// <summary>
    /// Unduh paket ke <c>Updates\&lt;versi&gt;\WorkPulseAgent.zip</c> dengan
    /// batas <c>size_bytes</c> + 1 MB. Koneksi putus / status bukan 2xx /
    /// ukuran berlebih → null dan berkas parsial dibuang.
    /// </summary>
    private async Task<string?> DownloadPackageAsync(UpdateInfo info, string versionDir, CancellationToken ct)
    {
        if (!Uri.TryCreate(_uploaderOptions.ServerBaseUrl, UriKind.Absolute, out var baseUri))
        {
            _logger.LogWarning("Update Agent {Version}: ServerBaseUrl tidak valid.", info.Version);
            return null;
        }

        var token = ReadTokenOrNull();
        if (string.IsNullOrWhiteSpace(token))
        {
            _logger.LogWarning("Update Agent {Version}: token belum ada (client belum terdaftar).", info.Version);
            return null;
        }

        // URL paket wajib path relatif same-origin di bawah endpoint
        // paket. URL absolut/protocol-relative dari manifest (mis. hasil
        // MITM respons config) ditolak SEBELUM Bearer token ditempel,
        // supaya token tidak bocor ke host lain.
        if (!TryResolvePackageUrl(baseUri, info.Url, out var url))
        {
            _logger.LogWarning(
                "Update Agent {Version}: URL paket ditolak (bukan path relatif same-origin).", info.Version);
            return null;
        }

        var zipPath = Path.Combine(versionDir, PackageFileName);
        var cap = info.SizeBytes > 0
            ? Math.Min(info.SizeBytes + SizeToleranceBytes, MaxPackageBytes)
            : MaxPackageBytes;

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            // Timeout HttpClient (bukan pembatalan pemanggil): unduhan gagal.
            _logger.LogWarning(ex, "Update Agent {Version}: unduhan paket timeout.", info.Version);
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(ex, "Update Agent {Version}: server tidak terjangkau saat mengunduh paket.", info.Version);
            return null;
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Update Agent {Version}: server menjawab HTTP {Status} untuk paket.", info.Version, (int)response.StatusCode);
                return null;
            }

            var aborted = false;
            try
            {
                await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var file = File.Create(zipPath);
                var buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > cap)
                    {
                        _logger.LogWarning(
                            "Update Agent {Version}: paket melebihi batas {Cap} byte; unduhan dibatalkan, berkas parsial dibuang.",
                            info.Version, cap);
                        aborted = true;
                        break;
                    }

                    await file.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException)
            {
                _logger.LogWarning(ex, "Update Agent {Version}: unduhan terputus di tengah; berkas parsial dibuang.", info.Version);
                DeleteQuietly(zipPath);
                return null;
            }

            if (aborted)
            {
                DeleteQuietly(zipPath);
                return null;
            }

            return zipPath;
        }
    }

    /// <summary>
    /// Salin seluruh isi direktori Agent ke <c>Updates\backup-&lt;versi-lama&gt;\</c>
    /// + tulis <c>backup.json</c> (versi lama, waktu, daftar file + hash).
    /// </summary>
    private string CreateBackup(string agentDir, string oldVersion)
    {
        var backupDir = Path.Combine(ResolveUpdatesDirectory(), "backup-" + oldVersion);
        if (Directory.Exists(backupDir))
        {
            Directory.Delete(backupDir, recursive: true);
        }

        if (File.Exists(backupDir))
        {
            throw new IOException($"Jalur backup sudah dipakai berkas: {backupDir}");
        }

        var entries = new List<BackupEntry>();
        CopyDirectoryRecursive(agentDir, backupDir, string.Empty, entries);
        var manifest = new BackupManifest(oldVersion, DateTimeOffset.UtcNow, entries);
        File.WriteAllText(
            Path.Combine(backupDir, BackupFileName),
            JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
        return backupDir;
    }

    private string? ReadTokenOrNull()
    {
        try
        {
            return _tokenStore.ReadToken();
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Update Agent: berkas token tidak bisa dibaca/dibuka.");
            return null;
        }
    }

    private bool IsConfigured() =>
        !string.IsNullOrWhiteSpace(_uploaderOptions.ServerBaseUrl)
        && !string.IsNullOrWhiteSpace(_uploaderOptions.ClientId);

    private string ResolveUpdatesDirectory()
    {
        var dir = _options.UpdatesDirectory;
        return string.IsNullOrWhiteSpace(dir) ? @"C:\ProgramData\WorkPulse\Updates\" : dir;
    }

    private string? GetAgentDirectory()
    {
        var exePath = _serviceOptions.AgentExePath;
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return null;
        }

        try
        {
            return Path.GetDirectoryName(Path.GetFullPath(exePath));
        }
        catch (Exception)
        {
            return null;
        }
    }

    private string SequenceStatePath() =>
        Path.Combine(ResolveUpdatesDirectory(), "installed-sequence.txt");

    private long ReadInstalledSequence()
    {
        try
        {
            return long.TryParse(File.ReadAllText(SequenceStatePath()).Trim(), out var value) ? value : 0;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private void WriteInstalledSequence(long sequence)
    {
        try
        {
            Directory.CreateDirectory(ResolveUpdatesDirectory());
            File.WriteAllText(SequenceStatePath(), sequence.ToString());
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Update Agent: sequence terpasang gagal disimpan.");
        }
    }

    private void MarkFailed(UpdateInfo info)
    {
        lock (_lock)
        {
            _failedVersions[info.Version] = info.Sha256;
        }
    }

    /// <summary>Baca versi file Agent lokal (FileVersionInfo). Null bila tidak bisa dibaca.</summary>
    internal static string? ReadLocalAgentVersion(string agentExePath)
    {
        if (string.IsNullOrWhiteSpace(agentExePath))
        {
            return null;
        }

        try
        {
            if (!File.Exists(agentExePath))
            {
                return null;
            }

            var info = FileVersionInfo.GetVersionInfo(agentExePath);
            return string.IsNullOrWhiteSpace(info.FileVersion) ? null : info.FileVersion;
        }
        catch (Exception)
        {
            return null;
        }
    }

    internal static string ComputeSha256Hex(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static void CopyDirectoryRecursive(string source, string dest, string relativePrefix, List<BackupEntry> entries)
    {
        Directory.CreateDirectory(dest);
        foreach (var file in Directory.GetFiles(source))
        {
            var name = Path.GetFileName(file);
            var target = Path.Combine(dest, name);
            File.Copy(file, target, overwrite: true);
            entries.Add(new BackupEntry(relativePrefix + name, ComputeSha256Hex(target)));
        }

        foreach (var dir in Directory.GetDirectories(source))
        {
            var name = Path.GetFileName(dir);
            CopyDirectoryRecursive(dir, Path.Combine(dest, name), relativePrefix + name + "/", entries);
        }
    }

    private static void CopyDirectoryExcluding(string source, string dest, string excludeFileName)
    {
        Directory.CreateDirectory(dest);
        foreach (var file in Directory.GetFiles(source))
        {
            if (string.Equals(Path.GetFileName(file), excludeFileName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            File.Copy(file, Path.Combine(dest, Path.GetFileName(file)), overwrite: true);
        }

        foreach (var dir in Directory.GetDirectories(source))
        {
            CopyDirectoryExcluding(dir, Path.Combine(dest, Path.GetFileName(dir)), excludeFileName);
        }
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception)
        {
            // Best-effort: berkas sisa tidak boleh menggagalkan update.
        }
    }

    private static void DeleteDirectoryQuietly(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception)
        {
            // Best-effort.
        }
    }

    private sealed record BackupEntry(string Path, string Sha256);

    private sealed record BackupManifest(string Version, DateTimeOffset BackedUpAt, IReadOnlyList<BackupEntry> Files);
}
