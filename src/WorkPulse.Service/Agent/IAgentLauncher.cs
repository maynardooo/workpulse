using WorkPulse.Service.Session;

namespace WorkPulse.Service.Agent;

public sealed record AgentProcessInfo
{
    public required int ProcessId { get; init; }
    public required int SessionId { get; init; }
    public required string UserSid { get; init; }
    public required DateTime StartTime { get; init; }
    public int RestartCount { get; init; }
    public DateTime LastRestartTime { get; init; }
    public required SafeProcessHandle ProcessHandle { get; init; }
    public bool HasExited { get; set; }
    public int ExitCode { get; set; }

    public static AgentProcessInfo Create(int processId, int sessionId, string userSid, SafeProcessHandle processHandle)
    {
        return new AgentProcessInfo
        {
            ProcessId = processId,
            SessionId = sessionId,
            UserSid = userSid,
            StartTime = DateTime.UtcNow,
            RestartCount = 0,
            LastRestartTime = DateTime.MinValue,
            ProcessHandle = processHandle,
            HasExited = false,
            ExitCode = 0
        };
    }

    public AgentProcessInfo WithRestart(int newProcessId, SafeProcessHandle newProcessHandle)
    {
        return this with
        {
            ProcessId = newProcessId,
            ProcessHandle = newProcessHandle,
            RestartCount = RestartCount + 1,
            LastRestartTime = DateTime.UtcNow,
            HasExited = false,
            ExitCode = 0
        };
    }
}

public interface IAgentLauncher
{
    Task<AgentProcessInfo> LaunchAgentAsync(SessionInfo sessionInfo, CancellationToken cancellationToken = default);
    Task<bool> StopAgentAsync(AgentProcessInfo processInfo, CancellationToken cancellationToken = default);
    bool IsProcessAlive(AgentProcessInfo processInfo);
}