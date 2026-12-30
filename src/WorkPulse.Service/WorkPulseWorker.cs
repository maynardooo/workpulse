using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Runtime.Versioning;
using WorkPulse.Service.Agent;
using WorkPulse.Service.Configuration;
using WorkPulse.Service.IPC;
using WorkPulse.Service.Session;
using WorkPulse.Service.Uploader;
using WorkPulse.Core.Domain;
using WorkPulse.Core.Storage;

namespace WorkPulse.Service;

public sealed class WorkPulseWorker : BackgroundService
{
    private readonly ISessionTracker _sessionTracker;
    private readonly IAgentLauncher _launcher;
    private readonly IAgentWatchdog _watchdog;
    private readonly IPipeServer _pipeServer;
    private readonly StateMachine _stateMachine;
    private readonly ServiceOptions _options;
    private readonly ILogger<WorkPulseWorker> _logger;
    private readonly ShutdownEventLogFallback _shutdownFallback;
    private readonly JsonlTailReader _tailReader;
    private readonly ConcurrentDictionary<int, AgentProcessInfo> _agents = new();

    // Gate serialisasi check-and-launch per sesi (lihat LaunchAndRegisterAsync):
    // tanpa ini, enumerasi startup dan handler Logon yang berjalan bersamaan
    // bisa sama-sama lolos dari cek ContainsKey lalu meluncurkan Agent yang
    // sama dua kali.
    private readonly SemaphoreSlim _launchGate = new(1, 1);
    private CancellationToken _stoppingToken;

    // Power event handling using Microsoft.Win32.SystemEvents
    private readonly object _powerLock = new();
    private volatile bool _powerSubscribed;

    public WorkPulseWorker(
        ISessionTracker sessionTracker,
        IAgentLauncher launcher,
        IAgentWatchdog watchdog,
        IPipeServer pipeServer,
        StateMachine stateMachine,
        ShutdownEventLogFallback shutdownFallback,
        JsonlTailReader tailReader,
        IOptions<ServiceOptions> options,
        ILogger<WorkPulseWorker> logger)
    {
        _sessionTracker = sessionTracker ?? throw new ArgumentNullException(nameof(sessionTracker));
        _launcher = launcher ?? throw new ArgumentNullException(nameof(launcher));
        _watchdog = watchdog ?? throw new ArgumentNullException(nameof(watchdog));
        _pipeServer = pipeServer ?? throw new ArgumentNullException(nameof(pipeServer));
        _stateMachine = stateMachine ?? throw new ArgumentNullException(nameof(stateMachine));
        _shutdownFallback = shutdownFallback ?? throw new ArgumentNullException(nameof(shutdownFallback));
        _tailReader = tailReader ?? throw new ArgumentNullException(nameof(tailReader));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Batas bawah pencarian Event Log untuk ShutdownEventLogFallback:
    /// akhir record JSONL terakhir (baca ekor file activity_*.jsonl terbaru
    /// di data dir); fallback ke _stateStart hanya bila belum ada file JSONL.
    /// Nilai lama (_stateStart = waktu start Service) membuat query mencari
    /// shutdown setelah Service start — tidak pernah cocok, secara konstruksi.
    /// </summary>
    internal DateTimeOffset ResolveFallbackAfterTime()
    {
        return _tailReader.GetLastRecordEndTime(_options.DataDirectory)
            ?? _stateMachine.GetStateStartForTest();
    }

    /// <summary>
    /// WP-SRVC-001: jaring pengaman kedua (setelah finally
    /// <see cref="ExecuteAsync"/>) — tutup interval terbuka bila worker
    /// berhenti tanpa melewati finally (mis. ExecuteAsync tidak pernah
    /// jalan). Idempotent: <see cref="StateMachine.CloseOpenInterval"/>
    /// tidak menulis dua kali.
    /// </summary>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        CloseOpenIntervalBestEffort();
    }

    public override void Dispose()
    {
        _launchGate.Dispose();
        base.Dispose();
    }

    /// <summary>
    /// Tutup interval terbuka (WP-SRVC-001), best-effort: kegagalan tulis
    /// di-log dan tidak menghentikan shutdown; <see cref="StateMachine"/>
    /// masih bisa retry di <c>Dispose</c>.
    /// </summary>
    private void CloseOpenIntervalBestEffort()
    {
        try
        {
            _stateMachine.CloseOpenInterval(DateTimeOffset.Now);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "WorkPulseWorker: GAGAL menutup interval terbuka saat stop (WP-SRVC-001)");
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stoppingToken = stoppingToken;
        _logger.LogInformation("WorkPulseWorker starting");
        _sessionTracker.SessionChanged += OnSessionChanged;

        // Subscribe to power events (requires Windows Forms/SystemEvents on non-Win10+)
        // These are critical for accurate sleep/hibernate tracking.
        // SystemEvents can throw PlatformNotSupportedException at startup in
        // Session 0 on some runtimes (seen 2026-12-24 on .NET 8.0.34: the same
        // subscription worked on 23 Dec). Power events are best-effort: if the
        // subscription fails, the Service must still start — sleep/wake then
        // degrades to lock/unlock + Event Log fallback instead of crashing.
        // Seam tes (ServiceOptions.DisableOsEventSourcesForTests): tes yang
        // harus deterministik terhadap event OS melewati langganan ini.
        if (OperatingSystem.IsWindows() && !_options.DisableOsEventSourcesForTests)
        {
            try
            {
                SubscribeToPowerEvents();
            }
            catch (PlatformNotSupportedException ex)
            {
                _logger.LogWarning(ex, "SystemEvents tidak didukung di sesi ini; pelacakan sleep/wake lewat power events nonaktif.");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Gagal subscribe power events; lanjut tanpa itu.");
            }
        }

        try
        {
            _ = _pipeServer.RunAsync(stoppingToken);
            await _sessionTracker.StartAsync(stoppingToken).ConfigureAwait(false);
            _stateMachine.StartBootLoginScreen();
            await LaunchAgentsForActiveSessionsAsync(stoppingToken).ConfigureAwait(false);

            // Rekonsiliasi marker shutdown yang hilang dari Event Log (fallback)
            // Dipanggil sekali saat Service start, sebelum loop utama.
            // Windows-only (ShutdownEventLogFallback pakai EventLogReader);
            // di Linux fallback tidak jalan (FindLastShutdownEventTime return null).
            // Seam tes yang sama: lewati fallback Event Log (menulis marker
            // shutdown langsung ke writer dari entri Event Log mesin).
            if (OperatingSystem.IsWindows() && !_options.DisableOsEventSourcesForTests)
            {
                try
                {
                    await _shutdownFallback.ReconcileMissingShutdownMarkerAsync(
                        ResolveFallbackAfterTime(), stoppingToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "ShutdownEventLogFallback gagal saat start Service; melanjutkan tanpa fallback.");
                }
            }

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await ReconcileAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    // Satu siklus reconcile yang gagal TIDAK BOLEH membunuh worker:
                    // log lalu lanjut ke siklus berikutnya (hard fallback — monitoring
                    // harus menyala lagi sendiri, bukan mati karena satu exception).
                    _logger.LogError(ex, "Reconcile failed; will retry on next cycle.");
                }

                try { await Task.Delay(TimeSpan.FromSeconds(_options.SessionPollIntervalSeconds), stoppingToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("WorkPulseWorker stopping (cancellation requested)");
        }
        finally
        {
            _logger.LogInformation("Stopping Agent pipe server");
            try { await _pipeServer.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) { _logger.LogWarning(ex, "Error stopping Agent pipe server"); }

            _sessionTracker.SessionChanged -= OnSessionChanged;
            if (OperatingSystem.IsWindows())
            {
                UnsubscribeFromPowerEvents();
            }
            // WP-SRVC-001: tutup interval terbuka SEBELUM Agent/tracker
            // berhenti — sumber event sudah dimatikan di atas (pipe
            // di-dispose, session/power di-unsubscribe), jadi tidak ada
            // transisi baru yang bisa balapan dengan penutupan ini.
            // No-op bila jalur shutdown OS sudah menulis interval + marker.
            CloseOpenIntervalBestEffort();
            await StopAllAgentsAsync().ConfigureAwait(false);
            try { await _sessionTracker.StopAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) { _logger.LogWarning(ex, "Error stopping session tracker"); }
            _logger.LogInformation("WorkPulseWorker stopped");
        }
    }

    [SupportedOSPlatform("windows")]
    private void SubscribeToPowerEvents()
    {
        if (_powerSubscribed) return;
        lock (_powerLock)
        {
            if (_powerSubscribed) return;
            Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;
            Microsoft.Win32.SystemEvents.SessionEnding += OnSessionEnding;
            _powerSubscribed = true;
            _logger.LogInformation("Subscribed to power and session events");
        }
    }

    [SupportedOSPlatform("windows")]
    private void UnsubscribeFromPowerEvents()
    {
        if (!_powerSubscribed) return;
        lock (_powerLock)
        {
            if (!_powerSubscribed) return;
            Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            Microsoft.Win32.SystemEvents.SessionEnding -= OnSessionEnding;
            _powerSubscribed = false;
        }
    }

    [SupportedOSPlatform("windows")]
    private void OnPowerModeChanged(object? sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        try
        {
            if (e.Mode == Microsoft.Win32.PowerModes.Suspend)
            {
                _logger.LogInformation("PowerModeChanged: SUSPEND detected");
                _stateMachine.OnSystemSleep(DateTimeOffset.Now);
            }
            else if (e.Mode == Microsoft.Win32.PowerModes.Resume)
            {
                _logger.LogInformation("PowerModeChanged: RESUME detected");
                _stateMachine.OnSystemWake(DateTimeOffset.Now);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error handling PowerModeChanged event");
        }
    }

    /// <summary>
    /// Delegasi tipis ke <see cref="HandleSessionEnding"/> (internal, bisa diuji).
    /// </summary>
    [SupportedOSPlatform("windows")]
    private void OnSessionEnding(object? sender, Microsoft.Win32.SessionEndingEventArgs e)
        => HandleSessionEnding(e);

    /// <summary>
    /// Handler SessionEnding: saat sistem shutdown, marker shutdown HARUS
    /// tertulis sebelum handler kembali (H-C3).
    ///
    /// Dua bug lama di sini:
    /// 1. <c>_ = OnShutdownAsync(e.Cancel)</c> fire-and-forget — proses bisa
    ///    mati sebelum penulisan marker selesai.
    /// 2. <c>cancel = true</c> di finally OnShutdownAsync hanya mengeset
    ///    parameter lokal — tidak berpengaruh ke apa pun.
    ///
    /// Perbaikan: handler ini sinkron (void) dan MENUNGGU penulisan selesai
    /// (dibatasi 10 detik — tulis JSONL lokal normalnya milidetik; handler
    /// tidak boleh menggantung shutdown selamanya bila disk macet).
    /// Sync-over-async di sini disengaja dan didokumentasikan: tidak ada
    /// bentuk async dari event handler ini, tidak ada SynchronizationContext
    /// di Windows Service (jadi tidak ada risiko deadlock), dan penulisan
    /// memakai CancellationToken.None di StateMachine sehingga tidak bisa
    /// dibatalkan di tengah jalan.
    ///
    /// e.Cancel SENGAJA tidak disentuh: menurut Microsoft Learn,
    /// Cancel=true berarti MEMINTA sesi terus berjalan (mem-veto
    /// shutdown/logoff) dan tidak ada jaminan dipenuhi — itu bukan sinyal
    /// "sedang menangani". Layanan monitoring tidak boleh mem-veto shutdown
    /// pengguna; yang dibutuhkan adalah menunggu tulis selesai, bukan
    /// membatalkan shutdown.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal void HandleSessionEnding(Microsoft.Win32.SessionEndingEventArgs e)
    {
        try
        {
            HandleSessionEndReason(e.Reason);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error handling SessionEnding event");
        }
    }

    /// <summary>
    /// Isi handler SessionEnding berdasarkan alasan berakhirnya sesi.
    /// Dipisah dari <see cref="HandleSessionEnding"/> agar bisa diuji dari
    /// WorkPulse.Service.Tests tanpa membangun SessionEndingEventArgs —
    /// konstruktornya melempar PlatformNotSupportedException di luar Windows.
    /// e.Cancel tidak pernah disentuh di jalur ini (lihat komentar di
    /// <see cref="HandleSessionEnding"/>): tidak ada penugasan ke e.Cancel
    /// di file ini.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal void HandleSessionEndReason(Microsoft.Win32.SessionEndReasons reason)
    {
        if (reason != Microsoft.Win32.SessionEndReasons.SystemShutdown)
            return;

        _logger.LogInformation("SessionEnding: SYSTEM_SHUTDOWN detected");
        WriteShutdownMarkerSynchronously();
    }

    /// <summary>
    /// Tulis marker shutdown dan TUNGGU sampai selesai (atau timeout 10 detik).
    /// Internal agar bisa diuji dari WorkPulse.Service.Tests
    /// (InternalsVisibleTo sudah ada di csproj).
    /// </summary>
    internal void WriteShutdownMarkerSynchronously()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            HandleSystemShutdownAsync(cts.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("Shutdown marker tidak selesai dalam 10 detik; melanjutkan shutdown tanpa menunggu.");
        }
    }

    /// <summary>
    /// Tulis interval terakhir + marker SHUTDOWN ke JSONL.
    /// Internal agar bisa diuji dari WorkPulse.Service.Tests.
    /// </summary>
    internal async Task HandleSystemShutdownAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await _stateMachine.OnSystemShutdownAsync(DateTimeOffset.Now, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("Shutdown completed: last interval and SHUTDOWN marker written");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during shutdown: {Message}", ex.Message);
        }
    }

    private async Task LaunchAgentsForActiveSessionsAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<SessionInfo> sessions;
        try { sessions = await _sessionTracker.GetActiveConsoleSessionsAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { _logger.LogError(ex, "Failed to enumerate active sessions at startup"); return; }

        _logger.LogInformation("Startup: found {Count} active console session(s)", sessions.Count);
        foreach (var session in sessions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await LaunchAndRegisterAsync(session, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ReconcileAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<SessionInfo> activeSessions;
        try { activeSessions = await _sessionTracker.GetActiveConsoleSessionsAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { _logger.LogWarning(ex, "Failed to enumerate active sessions during reconcile"); return; }

        SyncAgentsFromWatchdog();
        var activeSessionIds = new HashSet<int>(activeSessions.Select(s => s.SessionId));

        foreach (var session in activeSessions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_agents.ContainsKey(session.SessionId))
                await LaunchAndRegisterAsync(session, cancellationToken).ConfigureAwait(false);
        }

        foreach (var sessionId in _agents.Keys.ToList())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!activeSessionIds.Contains(sessionId) && _agents.TryGetValue(sessionId, out var processInfo))
            {
                _logger.LogInformation("SessionId={SessionId} no longer active; stopping Agent PID={ProcessId}", sessionId, processInfo.ProcessId);
                await StopAndUnregisterAsync(sessionId, processInfo, cancellationToken).ConfigureAwait(false);
            }
        }

        try { await _watchdog.CheckAndRestartAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { _logger.LogWarning(ex, "Watchdog check failed"); }

        // Pecah interval terbuka yang sudah lama berjalan agar sesi panjang tanpa
        // pergantian state tetap tercatat (JSONL → uploader → server → dashboard).
        // Best-effort: kegagalan di sini tidak boleh menghentikan reconcile.
        try { _stateMachine.SplitOpenIntervalIfStale(TimeSpan.FromMinutes(_options.IntervalSplitMinutes)); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { _logger.LogWarning(ex, "Interval split check failed"); }

        SyncAgentsFromWatchdog();
    }

    private void SyncAgentsFromWatchdog()
    {
        IReadOnlyDictionary<int, AgentProcessInfo> tracked;
        try { tracked = _watchdog.GetTrackedProcesses(); }
        catch (Exception ex) { _logger.LogWarning(ex, "Failed to get tracked processes from watchdog"); return; }

        foreach (var processInfo in tracked.Values)
        {
            if (_agents.TryGetValue(processInfo.SessionId, out var current) && current.ProcessId != processInfo.ProcessId)
            {
                _agents[processInfo.SessionId] = processInfo;
                _logger.LogInformation("Agent for SessionId={SessionId} restarted by watchdog: PID {OldPid} -> {NewPid}",
                    processInfo.SessionId, current.ProcessId, processInfo.ProcessId);
            }
        }
    }

    private async Task LaunchAndRegisterAsync(SessionInfo session, CancellationToken cancellationToken)
    {
        // Seluruh rangkaian cek ContainsKey -> launch -> register harus atomik
        // terhadap pemanggil lain: tanpa gate, dua pemanggil bersamaan (mis.
        // enumerasi startup + handler Logon) sama-sama lolos dari cek lalu
        // meluncurkan Agent yang sama dua kali (duplikat PID di log).
        await _launchGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_agents.ContainsKey(session.SessionId)) return;

            // API ini khusus Windows; aplikasi ini memang hanya jalan di Windows.
#pragma warning disable CA1416
            if (!PipeServerManager.IsValidUserSid(session.UserSid))
            {
                _logger.LogWarning("SID user tidak valid untuk SessionId={SessionId} UserSid={UserSid}; peluncuran Agent ditunda.", session.SessionId, session.UserSid);
                return;
            }
#pragma warning restore CA1416

            try
            {
                _pipeServer.EnsurePipeForSession(session.SessionId.ToString(), session.UserSid);
                var processInfo = await _launcher.LaunchAgentAsync(session, cancellationToken).ConfigureAwait(false);
                _agents[session.SessionId] = processInfo;

                await _watchdog.RegisterAsync(
                        processInfo,
                        session,
                        (s, token) => LaunchAgentWithFreshSessionAsync(s.SessionId, token),
                        cancellationToken)
                    .ConfigureAwait(false);

                _logger.LogInformation("Launched Agent PID={ProcessId} for SessionId={SessionId} User={UserName}",
                    processInfo.ProcessId, session.SessionId, session.UserName);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to launch Agent for SessionId={SessionId} User={UserName}",
                    session.SessionId, session.UserName);
            }
        }
        finally
        {
            _launchGate.Release();
        }
    }

    /// <summary>
    /// Meluncurkan Agent dengan <see cref="SessionInfo"/> yang di-query ulang
    /// (token user segar) pada SETIAP percobaan, bukan memakai SessionInfo yang
    /// ditangkap saat registrasi. Alasannya: <see cref="ISessionTracker"/>
    /// menutup handle token lama tiap kali sesi di-enumerasi ulang
    /// (SessionTracker menutup token lama saat RefreshSessionInfo, dan
    /// ReconcileAsync meng-enumerasi tiap 30 detik) — jadi token di SessionInfo
    /// tangkapan sudah mati saat watchdog retry, dan DuplicateTokenEx selalu
    /// gagal dengan Win32 Error 6 (insiden Dell 2026-12-24: 5 percobaan gagal,
    /// cap, lalu window mengisi dirinya sendiri). Tanpa refresh ini, retry
    /// cooldown pun akan gagal selamanya dengan token yang sama.
    /// Internal (bukan private) agar logika refresh ini bisa diuji langsung
    /// dari WorkPulse.Service.Tests (InternalsVisibleTo sudah ada di csproj).
    /// </summary>
    internal async Task<AgentProcessInfo> LaunchAgentWithFreshSessionAsync(int sessionId, CancellationToken cancellationToken)
    {
        var fresh = await _sessionTracker.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (fresh is null)
            throw new InvalidOperationException($"Sesi {sessionId} tidak lagi dikenal; tidak bisa me-restart Agent.");

        return await _launcher.LaunchAgentAsync(fresh, cancellationToken).ConfigureAwait(false);
    }

    private async Task StopAndUnregisterAsync(int sessionId, AgentProcessInfo processInfo, CancellationToken cancellationToken)
    {
        _agents.TryRemove(sessionId, out _);
        _pipeServer.RemovePipeForSession(sessionId.ToString());

        try
        {
            var graceful = await _launcher.StopAgentAsync(processInfo, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("Stopped Agent PID={ProcessId} SessionId={SessionId} (graceful={Graceful})",
                processInfo.ProcessId, sessionId, graceful);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to stop Agent PID={ProcessId} SessionId={SessionId}",
                processInfo.ProcessId, sessionId);
        }

        try { await _watchdog.UnregisterAsync(processInfo.ProcessId, cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { _logger.LogWarning(ex, "Failed to unregister Agent PID={ProcessId}", processInfo.ProcessId); }
    }

    private async Task StopAllAgentsAsync()
    {
        var snapshot = _agents.ToArray();
        if (snapshot.Length == 0) return;

        _logger.LogInformation("Shutdown: stopping {Count} Agent(s)", snapshot.Length);
        foreach (var (sessionId, processInfo) in snapshot)
        {
            try
            {
                var graceful = await _launcher.StopAgentAsync(processInfo, CancellationToken.None).ConfigureAwait(false);
                _logger.LogInformation("Shutdown: stopped Agent PID={ProcessId} SessionId={SessionId} (graceful={Graceful})",
                    processInfo.ProcessId, sessionId, graceful);
            }
            catch (Exception ex) { _logger.LogWarning(ex, "Shutdown: failed to stop Agent PID={ProcessId} SessionId={SessionId}", processInfo.ProcessId, sessionId); }

            try { await _watchdog.UnregisterAsync(processInfo.ProcessId, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) { _logger.LogWarning(ex, "Shutdown: failed to unregister Agent PID={ProcessId}", processInfo.ProcessId); }
        }
        _agents.Clear();
    }

    private void OnSessionChanged(object? sender, SessionChangeEventArgs e)
    {
        _ = HandleSessionChangeAsync(e, _stoppingToken);
    }

    private async Task HandleSessionChangeAsync(SessionChangeEventArgs e, CancellationToken cancellationToken)
    {
        try
        {
            switch (e.Reason)
            {
                case SessionChangeReason.Logon:
                case SessionChangeReason.ConsoleConnect:
                case SessionChangeReason.RemoteConnect:
                    {
                        var session = await _sessionTracker.GetSessionAsync(e.SessionId, cancellationToken)
                            .ConfigureAwait(false);

                        if (session is null)
                        {
                            _logger.LogWarning("Session change {Reason} for unknown SessionId={SessionId}", e.Reason, e.SessionId);
                            return;
                        }

                        if (!session.IsConsole)
                        {
                            _logger.LogDebug("Ignoring {Reason} for non-console SessionId={SessionId}", e.Reason, e.SessionId);
                            return;
                        }

                        if (session.State is not (SessionState.Active or SessionState.Connected))
                        {
                            _logger.LogDebug("Ignoring {Reason} for SessionId={SessionId} in state {State}", e.Reason, e.SessionId, session.State);
                            return;
                        }

                        if (e.Reason == SessionChangeReason.Logon)
                        {
                            // Konversi UTC DateTime ke local DateTimeOffset untuk konsistensi timestamp
                            var localLogonTime = TimeZoneInfo.ConvertTime(session.LogonTime, TimeZoneInfo.Utc, TimeZoneInfo.Local);
                            _stateMachine.OnUserLogon(new DateTimeOffset(localLogonTime));
                        }

                        await LaunchAndRegisterAsync(session, cancellationToken).ConfigureAwait(false);
                        break;
                    }

                case SessionChangeReason.Logoff:
                    {
                        SyncAgentsFromWatchdog();
                        if (_agents.TryGetValue(e.SessionId, out var processInfo))
                        {
                            _logger.LogInformation("SessionId={SessionId} logged off; stopping its Agent PID={ProcessId}", e.SessionId, processInfo.ProcessId);
                            await StopAndUnregisterAsync(e.SessionId, processInfo, cancellationToken).ConfigureAwait(false);
                        }
                        break;
                    }

                case SessionChangeReason.Lock:
                    {
                        // Gunakan waktu event diterima (DateTimeOffset.Now) bukan WTSLogonTime yang basi.
                        // WTSLogonTime sering gagal (ERROR_NOT_SUPPORTED) dan fallback ke UtcNow
                        // yang di-refresh hanya tiap 30 detik, menyebabkan timestamp mundur.
                        var eventTime = DateTimeOffset.Now;
                        _stateMachine.OnScreenLocked(eventTime);
                        _logger.LogInformation("SessionId={SessionId} locked; state → LOCKED at {Time:O}", e.SessionId, eventTime);
                        break;
                    }

                case SessionChangeReason.Unlock:
                    {
                        // Kesempatan retry lebih awal: kondisi sudah berubah (sesi
                        // dibuka, LockApp sudah pergi). Best-effort saja — check ini
                        // tetap menghormati cap/cooldown watchdog, jadi tidak bisa
                        // membanjiri restart.
                        try
                        {
                            await _watchdog.CheckAndRestartAsync(cancellationToken).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Watchdog check on unlock failed for SessionId={SessionId}", e.SessionId);
                        }

                        // Gunakan waktu event diterima, bukan WTSLogonTime yang basi.
                        var eventTime = DateTimeOffset.Now;
                        _stateMachine.OnScreenUnlocked(eventTime);
                        _logger.LogInformation("SessionId={SessionId} unlocked; state restored at {Time:O}", e.SessionId, eventTime);
                        break;
                    }

                case SessionChangeReason.ConsoleDisconnect:
                case SessionChangeReason.RemoteDisconnect:
                case SessionChangeReason.RemoteControl:
                case SessionChangeReason.Unknown:
                default:
                    {
                        _logger.LogDebug("Session change {Reason} for SessionId={SessionId}; no action", e.Reason, e.SessionId);
                        break;
                    }
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogDebug("Session change handling cancelled for SessionId={SessionId}", e.SessionId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error handling session change {Reason} for SessionId={SessionId}", e.Reason, e.SessionId);
        }
    }
}