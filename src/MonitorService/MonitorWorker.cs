using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MonitoringKantor.Service.Agent;
using MonitoringKantor.Service.Configuration;
using MonitoringKantor.Service.Session;
using MonitoringKantor.Service.IPC;
using MonitoringKantor.Service.Storage;
using System.Runtime.Versioning;

namespace MonitoringKantor.Service;

/// <summary>
/// BackgroundService utama Milestone 4: meluncurkan dan mengawasi MonitorAgent
/// untuk setiap sesi console pengguna yang aktif.
/// - Startup: enumerate sesi aktif, launch Agent untuk tiap sesi.
/// - Event SessionChanged: Logon → launch; Logoff → stop; Lock → biarkan hidup;
///   Unlock → hanya verifikasi; ConsoleConnect/Disconnect → pantau saja.
/// - Loop periodik: cocokkan sesi aktif dengan Agent hidup, lalu watchdog check.
/// - Shutdown: hentikan semua Agent secara graceful, stop session tracker.
/// </summary>
public sealed class MonitorWorker : BackgroundService
{
    private readonly ISessionTracker _sessionTracker;
    private readonly IAgentLauncher _launcher;
    private readonly IAgentWatchdog _watchdog;
    private readonly IPipeServer _pipeServer;
    private readonly IAgentObservationStore _observationStore;
    private readonly ServiceOptions _options;
    private readonly ReportRetentionService _retentionService;
    private readonly ILogger<MonitorWorker> _logger;

    /// <summary>
    /// Agent yang sedang berjalan, keyed by SessionId.
    /// </summary>
    private readonly ConcurrentDictionary<int, AgentProcessInfo> _agents = new();

    /// <summary>
    /// Token pembatalan dari ExecuteAsync; dipakai handler event sesi
    /// (fire-and-forget) agar bisa dibatalkan saat service berhenti.
    /// </summary>
    private CancellationToken _stoppingToken;

    public MonitorWorker(
        ISessionTracker sessionTracker,
        IAgentLauncher launcher,
        IAgentWatchdog watchdog,
        IPipeServer pipeServer,
        IAgentObservationStore observationStore,
        IOptions<ServiceOptions> options,
        ReportRetentionService retentionService,
        ILogger<MonitorWorker> logger)
    {
        _sessionTracker = sessionTracker ?? throw new ArgumentNullException(nameof(sessionTracker));
        _launcher = launcher ?? throw new ArgumentNullException(nameof(launcher));
        _watchdog = watchdog ?? throw new ArgumentNullException(nameof(watchdog));
        _pipeServer = pipeServer ?? throw new ArgumentNullException(nameof(pipeServer));
        _observationStore = observationStore ?? throw new ArgumentNullException(nameof(observationStore));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _retentionService = retentionService ?? throw new ArgumentNullException(nameof(retentionService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stoppingToken = stoppingToken;
        _logger.LogInformation("MonitorWorker starting");

        _sessionTracker.SessionChanged += OnSessionChanged;

        try
        {
            _logger.LogInformation("Starting Agent pipe server");
            _ = _pipeServer.RunAsync(stoppingToken);
            _ = _retentionService.StartAsync(stoppingToken);

            await _sessionTracker.StartAsync(stoppingToken).ConfigureAwait(false);
            await LaunchAgentsForActiveSessionsAsync(stoppingToken).ConfigureAwait(false);

            while (!stoppingToken.IsCancellationRequested)
            {
                await ReconcileAsync(stoppingToken).ConfigureAwait(false);

                try
                {
                    await Task.Delay(
                        TimeSpan.FromSeconds(_options.SessionPollIntervalSeconds),
                        stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("MonitorWorker stopping (cancellation requested)");
        }
        finally
        {
            _logger.LogInformation("Stopping Agent pipe server");
            try
            {
                await _pipeServer.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error stopping Agent pipe server");
            }
            try
            {
                await _retentionService.StopAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error stopping retention service");
            }

            _sessionTracker.SessionChanged -= OnSessionChanged;
            await StopAllAgentsAsync().ConfigureAwait(false);

            try
            {
                await _sessionTracker.StopAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error stopping session tracker");
            }

            _logger.LogInformation("MonitorWorker stopped");
        }
    }

    /// <summary>
    /// Startup: launch Agent untuk semua sesi console aktif saat ini.
    /// </summary>
    private async Task LaunchAgentsForActiveSessionsAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<SessionInfo> sessions;
        try
        {
            sessions = await _sessionTracker.GetActiveConsoleSessionsAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to enumerate active sessions at startup");
            return;
        }

        _logger.LogInformation("Startup: found {Count} active console session(s)", sessions.Count);

        foreach (var session in sessions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await LaunchAndRegisterAsync(session, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Rekonsiliasi periodik: sesi aktif tanpa Agent → launch; Agent hidup tanpa
    /// sesi aktif → stop; lalu watchdog check untuk restart Agent yang crash.
    /// </summary>
    private async Task ReconcileAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<SessionInfo> activeSessions;
        try
        {
            activeSessions = await _sessionTracker.GetActiveConsoleSessionsAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to enumerate active sessions during reconcile");
            return;
        }

        // Refresh PID dari watchdog dulu (watchdog mungkin sudah me-restart Agent).
        SyncAgentsFromWatchdog();

        var activeSessionIds = new HashSet<int>(activeSessions.Select(s => s.SessionId));

        // Sesi aktif tapi belum ada Agent → launch.
        foreach (var session in activeSessions)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!_agents.ContainsKey(session.SessionId))
            {
                await LaunchAndRegisterAsync(session, cancellationToken).ConfigureAwait(false);
            }
        }

        // Agent hidup tapi sesinya sudah tidak aktif → stop + unregister.
        foreach (var sessionId in _agents.Keys.ToList())
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!activeSessionIds.Contains(sessionId)
                && _agents.TryGetValue(sessionId, out var processInfo))
            {
                _logger.LogInformation(
                    "SessionId={SessionId} no longer active; stopping its Agent PID={ProcessId}",
                    sessionId, processInfo.ProcessId);
                await StopAndUnregisterAsync(sessionId, processInfo, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        // Watchdog: cek liveness dan restart Agent yang sudah exit.
        try
        {
            await _watchdog.CheckAndRestartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Watchdog check failed");
        }

        // PID bisa berubah setelah watchdog restart; sinkronkan lagi.
        SyncAgentsFromWatchdog();
    }

    /// <summary>
    /// Memperbarui entri <see cref="_agents"/> dengan ProcessInfo terbaru dari
    /// watchdog (PID berubah saat watchdog me-restart Agent). Hanya memperbarui
    /// sesi yang sudah dilacak; tidak mengadopsi Agent yang tidak dikenal.
    /// </summary>
    private void SyncAgentsFromWatchdog()
    {
        IReadOnlyDictionary<int, AgentProcessInfo> tracked;
        try
        {
            tracked = _watchdog.GetTrackedProcesses();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to get tracked processes from watchdog");
            return;
        }

        foreach (var processInfo in tracked.Values)
        {
            if (_agents.TryGetValue(processInfo.SessionId, out var current)
                && current.ProcessId != processInfo.ProcessId)
            {
                _agents[processInfo.SessionId] = processInfo;
                _logger.LogInformation(
                    "Agent for SessionId={SessionId} restarted by watchdog: PID {OldPid} -> {NewPid}",
                    processInfo.SessionId, current.ProcessId, processInfo.ProcessId);
            }
        }
    }

    /// <summary>
    /// Meluncurkan Agent untuk satu sesi lalu mendaftarkannya ke watchdog.
    /// Kegagalan launch hanya di-log; loop berikutnya akan mencoba lagi.
    /// </summary>
    private async Task LaunchAndRegisterAsync(SessionInfo session, CancellationToken cancellationToken)
    {
        if (_agents.ContainsKey(session.SessionId))
        {
            return;
        }

        // Jangan launch Agent kalau SID user belum valid (mis. saat boot sebelum
        // user login). Pipe tidak akan dibuat tanpa SID valid, sehingga Agent
        // akan selalu ACCESS DENIED. Tunda launch sampai SID valid; reconcile
        // loop / session Logon akan memanggil lagi.
        // API ini khusus Windows; aplikasi ini memang hanya jalan di Windows.
#pragma warning disable CA1416
        if (!PipeServerManager.IsValidUserSid(session.UserSid))
        {
            _logger.LogWarning("SID user tidak valid untuk SessionId={SessionId} UserSid={UserSid}; peluncuran Agent ditunda sampai SID valid.", session.SessionId, session.UserSid);
            return;
        }
#pragma warning restore CA1416

        try
        {
            // Pastikan pipe per-SID didengarkan sebelum Agent mencoba koneksi.
            _pipeServer.EnsurePipeForSession(session.SessionId.ToString(), session.UserSid);

            var processInfo = await _launcher.LaunchAgentAsync(session, cancellationToken)
                .ConfigureAwait(false);

            _agents[session.SessionId] = processInfo;

            await _watchdog.RegisterAsync(
                    processInfo,
                    session,
                    (s, token) => _launcher.LaunchAgentAsync(s, token),
                    cancellationToken)
                .ConfigureAwait(false);

            _logger.LogInformation(
                "Launched Agent PID={ProcessId} for SessionId={SessionId} User={UserName}",
                processInfo.ProcessId, session.SessionId, session.UserName);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Failed to launch Agent for SessionId={SessionId} User={UserName}",
                session.SessionId, session.UserName);
        }
    }

    /// <summary>
    /// Menghentikan satu Agent secara graceful lalu menghapusnya dari watchdog
    /// dan dari pelacakan lokal.
    /// </summary>
    private async Task StopAndUnregisterAsync(
        int sessionId,
        AgentProcessInfo processInfo,
        CancellationToken cancellationToken)
    {
        // Hapus dari map dulu agar reconcile bersamaan tidak mencoba stop dua kali.
        _agents.TryRemove(sessionId, out _);

        // Hentikan pipe per-SID untuk sesi ini.
        _pipeServer.RemovePipeForSession(sessionId.ToString());

        try
        {
            var graceful = await _launcher.StopAgentAsync(processInfo, cancellationToken)
                .ConfigureAwait(false);
            _logger.LogInformation(
                "Stopped Agent PID={ProcessId} SessionId={SessionId} (graceful={Graceful})",
                processInfo.ProcessId, sessionId, graceful);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Failed to stop Agent PID={ProcessId} SessionId={SessionId}",
                processInfo.ProcessId, sessionId);
        }

        try
        {
            await _watchdog.UnregisterAsync(processInfo.ProcessId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Failed to unregister Agent PID={ProcessId}",
                processInfo.ProcessId);
        }
    }

    /// <summary>
    /// Shutdown: hentikan semua Agent (graceful) dan unregister semuanya.
    /// Memakai CancellationToken.None agar penghentian tidak ikut dibatalkan
    /// oleh token stop yang sudah dibatalkan.
    /// </summary>
    private async Task StopAllAgentsAsync()
    {
        var snapshot = _agents.ToArray();
        if (snapshot.Length == 0)
        {
            return;
        }

        _logger.LogInformation("Shutdown: stopping {Count} Agent(s)", snapshot.Length);

        foreach (var (sessionId, processInfo) in snapshot)
        {
            try
            {
                var graceful = await _launcher.StopAgentAsync(processInfo, CancellationToken.None)
                    .ConfigureAwait(false);
                _logger.LogInformation(
                    "Shutdown: stopped Agent PID={ProcessId} SessionId={SessionId} (graceful={Graceful})",
                    processInfo.ProcessId, sessionId, graceful);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Shutdown: failed to stop Agent PID={ProcessId} SessionId={SessionId}",
                    processInfo.ProcessId, sessionId);
            }

            try
            {
                await _watchdog.UnregisterAsync(processInfo.ProcessId, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Shutdown: failed to unregister Agent PID={ProcessId}",
                    processInfo.ProcessId);
            }
        }

        _agents.Clear();
    }

    /// <summary>
    /// Handler event sesi. Fire-and-forget: thread message loop sesi tidak boleh
    /// diblokir; semua pekerjaan async dijalankan di task terpisah.
    /// </summary>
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
                            _logger.LogWarning(
                                "Session change {Reason} for unknown SessionId={SessionId}",
                                e.Reason, e.SessionId);
                            return;
                        }

                        if (!session.IsConsole)
                        {
                            _logger.LogDebug(
                                "Ignoring {Reason} for non-console SessionId={SessionId}",
                                e.Reason, e.SessionId);
                            return;
                        }

                        if (session.State is not (SessionState.Active or SessionState.Connected))
                        {
                            _logger.LogDebug(
                                "Ignoring {Reason} for SessionId={SessionId} in state {State}",
                                e.Reason, e.SessionId, session.State);
                            return;
                        }

                        await LaunchAndRegisterAsync(session, cancellationToken).ConfigureAwait(false);
                        break;
                    }

                case SessionChangeReason.Logoff:
                    {
                        SyncAgentsFromWatchdog();

                        if (_agents.TryGetValue(e.SessionId, out var processInfo))
                        {
                            _logger.LogInformation(
                                "SessionId={SessionId} logged off; stopping its Agent PID={ProcessId}",
                                e.SessionId, processInfo.ProcessId);
                            await StopAndUnregisterAsync(e.SessionId, processInfo, cancellationToken)
                                .ConfigureAwait(false);
                        }
                        else
                        {
                            _logger.LogDebug(
                                "No Agent tracked for SessionId={SessionId} on Logoff",
                                e.SessionId);
                        }

                        break;
                    }

                case SessionChangeReason.Lock:
                    {
                        // Lock: Agent tetap hidup, jangan di-stop, jangan di-restart.
                        _logger.LogInformation(
                            "SessionId={SessionId} locked; Agent left running",
                            e.SessionId);
                        break;
                    }

                case SessionChangeReason.Unlock:
                    {
                        // Unlock: jangan restart; hanya verifikasi Agent masih hidup.
                        SyncAgentsFromWatchdog();

                        if (_agents.TryGetValue(e.SessionId, out var processInfo))
                        {
                            var alive = _launcher.IsProcessAlive(processInfo);
                            _logger.LogInformation(
                                "SessionId={SessionId} unlocked; Agent PID={ProcessId} alive={Alive}",
                                e.SessionId, processInfo.ProcessId, alive);
                        }

                        break;
                    }

                case SessionChangeReason.ConsoleDisconnect:
                case SessionChangeReason.RemoteDisconnect:
                case SessionChangeReason.RemoteControl:
                case SessionChangeReason.Unknown:
                default:
                    {
                        // Hanya dipantau; loop reconcile akan menghentikan Agent
                        // bila sesinya sudah tidak aktif lagi.
                        _logger.LogDebug(
                            "Session change {Reason} for SessionId={SessionId}; no action",
                            e.Reason, e.SessionId);
                        break;
                    }
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogDebug(
                "Session change handling cancelled for SessionId={SessionId}",
                e.SessionId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Error handling session change {Reason} for SessionId={SessionId}",
                e.Reason, e.SessionId);
        }
    }
}
