using System.Collections.Concurrent;
using System.Threading;
using Microsoft.Extensions.Logging;
using WorkPulse.Service.Session;

namespace WorkPulse.Service.Agent;

/// <summary>
/// Implementasi <see cref="IAgentWatchdog"/> yang memantau proses Agent.
/// Saat ini hanya stub — implementasi penuh dengan restart policy akan ditambahkan.
/// </summary>
public sealed class AgentWatchdog : IAgentWatchdog
{
    private readonly ILogger<AgentWatchdog> _logger;
    private readonly ConcurrentDictionary<int, AgentProcessInfo> _processes = new();

    public AgentWatchdog(ILogger<AgentWatchdog> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task RegisterAsync(
        AgentProcessInfo processInfo,
        SessionInfo sessionInfo,
        Func<SessionInfo, CancellationToken, Task<AgentProcessInfo>> launchFunc,
        CancellationToken cancellationToken = default)
    {
        _processes[processInfo.ProcessId] = processInfo;
        _logger.LogInformation("Watchdog: mendaftarkan Agent PID={ProcessId} SessionId={SessionId}",
            processInfo.ProcessId, sessionInfo.SessionId);
        return Task.CompletedTask;
    }

    public Task UnregisterAsync(int processId, CancellationToken cancellationToken = default)
    {
        _processes.TryRemove(processId, out _);
        return Task.CompletedTask;
    }

    public Task CheckAndRestartAsync(CancellationToken cancellationToken = default)
    {
        return Task.CompletedTask;
    }

    public Task UpdateHeartbeatAsync(string sessionId, DateTimeOffset receivedAt, CancellationToken cancellationToken = default)
    {
        return Task.CompletedTask;
    }

    public IReadOnlyDictionary<int, AgentProcessInfo> GetTrackedProcesses() => _processes;

    public bool IsRunning => true;
}