using WorkPulse.Service.Configuration;
using WorkPulse.Service.Session;

namespace WorkPulse.Service.Agent;

public interface IAgentWatchdog
{
    Task RegisterAsync(
        AgentProcessInfo processInfo,
        SessionInfo sessionInfo,
        Func<SessionInfo, CancellationToken, Task<AgentProcessInfo>> launchFunc,
        CancellationToken cancellationToken = default);

    Task UnregisterAsync(int processId, CancellationToken cancellationToken = default);
    Task CheckAndRestartAsync(CancellationToken cancellationToken = default);
    Task UpdateHeartbeatAsync(string sessionId, DateTimeOffset receivedAt, CancellationToken cancellationToken = default);
    IReadOnlyDictionary<int, AgentProcessInfo> GetTrackedProcesses();
    bool IsRunning { get; }
}