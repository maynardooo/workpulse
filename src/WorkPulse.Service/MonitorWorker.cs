using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WorkPulse.Service.Agent;
using WorkPulse.Service.Configuration;
using WorkPulse.Service.IPC;
using WorkPulse.Service.Session;
using WorkPulse.Core.Domain;
using System.Runtime.Versioning;

namespace WorkPulse.Service;

public sealed class MonitorWorker : BackgroundService
{
    private readonly ISessionTracker _sessionTracker;
    private readonly IAgentLauncher _launcher;
    private readonly IAgentWatchdog _watchdog;
    private readonly IPipeServer _pipeServer;
    private readonly StateMachine _stateMachine;
    private readonly ServiceOptions _options;
    private readonly ILogger<MonitorWorker> _logger;
    private readonly ConcurrentDictionary<int, AgentProcessInfo> _agents = new();
    private CancellationToken _stoppingToken;

    public MonitorWorker(
        ISessionTracker sessionTracker,
        IAgentLauncher launcher,
        IAgentWatchdog watchdog,
        IPipeServer pipeServer,
        StateMachine stateMachine,
        IOptions<ServiceOptions> options,
        ILogger<MonitorWorker> logger)
    {
        _sessionTracker = sessionTracker ?? throw new ArgumentNullException(nameof(sessionTracker));
        _launcher = launcher ?? throw new ArgumentNullException(nameof(launcher));
        _watchdog = watchdog ?? throw new ArgumentNullException(nameof(watchdog));
        _pipeServer = pipeServer ?? throw new ArgumentNullException(nameof(pipeServer));
        _stateMachine = stateMachine ?? throw new ArgumentNullException(nameof(stateMachine));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stoppingToken = stoppingToken;
        _logger.LogInformation("MonitorWorker starting");
        _sessionTracker.SessionChanged += OnSessionChanged;

        try
        {
            _ = _pipeServer.RunAsync(stoppingToken);
            await _sessionTracker.StartAsync(stoppingToken).ConfigureAwait(false);
            _stateMachine.StartBootLoginScreen();
            await LaunchAgentsForActiveSessionsAsync(stoppingToken).ConfigureAwait(false);

            while (!stoppingToken.IsCancellationRequested)
            {
                await ReconcileAsync(stoppingToken).ConfigureAwait(false);
                try { await Task.Delay(TimeSpan.FromSeconds(_options.SessionPollIntervalSeconds), stoppingToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("MonitorWorker stopping (cancellation requested)");
        }
        finally
        {
            _logger.LogInformation("Stopping Agent pipe server");
            try { await _pipeServer.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) { _logger.LogWarning(ex, "Error stopping Agent pipe server"); }

            _sessionTracker.SessionChanged -= OnSessionChanged;
            await StopAllAgentsAsync().ConfigureAwait(false);
            try { await _sessionTracker.StopAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) { _logger.LogWarning(ex, "Error stopping session tracker"); }
            _logger.LogInformation("MonitorWorker stopped");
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
                    (s, token) => _launcher.LaunchAgentAsync(s, token),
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
                        // Konversi UTC DateTime ke local DateTimeOffset untuk konsistensi timestamp
                        var utcTime = _sessionTracker.GetSessionTime(e.SessionId);
                        var localTime = TimeZoneInfo.ConvertTime(utcTime, TimeZoneInfo.Utc, TimeZoneInfo.Local);
                        _stateMachine.OnScreenLocked(new DateTimeOffset(localTime));
                        _logger.LogInformation("SessionId={SessionId} locked; state → LOCKED at {Time:O}", e.SessionId, localTime);
                        break;
                    }

                case SessionChangeReason.Unlock:
                    {
                        // Konversi UTC DateTime ke local DateTimeOffset untuk konsistensi timestamp
                        var utcTime = _sessionTracker.GetSessionTime(e.SessionId);
                        var localTime = TimeZoneInfo.ConvertTime(utcTime, TimeZoneInfo.Utc, TimeZoneInfo.Local);
                        _stateMachine.OnScreenUnlocked(new DateTimeOffset(localTime));
                        _logger.LogInformation("SessionId={SessionId} unlocked; state restored at {Time:O}", e.SessionId, localTime);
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