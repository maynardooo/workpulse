using System.Collections.Concurrent;
using MonitoringKantor.Service.Agent;
using MonitoringKantor.Service.Session;

namespace MonitoringKantor.Service.Tests.Fakes;

/// <summary>
/// Fake implementation of IAgentLauncher for unit testing.
/// Tracks launch/stop calls without creating real processes.
/// </summary>
public sealed class FakeAgentLauncher : IAgentLauncher
{
    private readonly ConcurrentDictionary<int, AgentProcessInfo> _processes = new();
    private int _nextPid = 1000;
    private int _nextHandle = 2000;

    // Configuration for test scenarios
    public bool ShouldFailLaunch { get; set; }
    public string LaunchFailureMessage { get; set; } = "Simulated launch failure";
    public int LaunchFailureErrorCode { get; set; } = 5; // ERROR_ACCESS_DENIED
    public TimeSpan LaunchDelay { get; set; } = TimeSpan.Zero;

    public IReadOnlyDictionary<int, AgentProcessInfo> LaunchedProcesses => _processes;

    public Task<AgentProcessInfo> LaunchAgentAsync(SessionInfo sessionInfo, CancellationToken cancellationToken = default)
    {
        if (sessionInfo.UserToken == nint.Zero)
        {
            throw new ArgumentException("SessionInfo must have a valid UserToken", nameof(sessionInfo));
        }

        if (LaunchDelay > TimeSpan.Zero)
        {
            Task.Delay(LaunchDelay, cancellationToken).Wait(cancellationToken);
        }

        if (ShouldFailLaunch)
        {
            var ex = new InvalidOperationException(LaunchFailureMessage);
            ex.HResult = LaunchFailureErrorCode;
            throw ex;
        }

        var pid = Interlocked.Increment(ref _nextPid);
        var handle = (nint)Interlocked.Increment(ref _nextHandle);

        var processInfo = AgentProcessInfo.Create(pid, sessionInfo.SessionId, sessionInfo.UserSid, handle);
        _processes[pid] = processInfo;

        return Task.FromResult(processInfo);
    }

    public Task<bool> StopAgentAsync(AgentProcessInfo processInfo, CancellationToken cancellationToken = default)
    {
        if (_processes.TryGetValue(processInfo.ProcessId, out var tracked))
        {
            tracked.HasExited = true;
            tracked.ExitCode = 0; // Graceful exit
            return Task.FromResult(true);
        }
        return Task.FromResult(false);
    }

    public bool IsProcessAlive(AgentProcessInfo processInfo)
    {
        if (_processes.TryGetValue(processInfo.ProcessId, out var tracked))
        {
            return !tracked.HasExited;
        }
        return false;
    }

    /// <summary>
    /// Mensimulasikan proses crash untuk testing watchdog.
    /// </summary>
    public void SimulateProcessCrash(int processId, int exitCode = -1)
    {
        if (_processes.TryGetValue(processId, out var tracked))
        {
            tracked.HasExited = true;
            tracked.ExitCode = exitCode;
        }
    }

    /// <summary>
    /// Mensimulasikan proses hang (tidak keluar tapi tidak responsif).
    /// </summary>
    public void SimulateProcessHang(int processId)
    {
        // Process still "alive" but won't respond to stop gracefully
        if (_processes.TryGetValue(processId, out var tracked))
        {
            tracked.HasExited = false;
        }
    }

    /// <summary>
    /// Reset state untuk test berikutnya.
    /// </summary>
    public void Reset()
    {
        _processes.Clear();
        _nextPid = 1000;
        _nextHandle = 2000;
        ShouldFailLaunch = false;
        LaunchFailureMessage = "Simulated launch failure";
        LaunchFailureErrorCode = 5;
        LaunchDelay = TimeSpan.Zero;
    }
}