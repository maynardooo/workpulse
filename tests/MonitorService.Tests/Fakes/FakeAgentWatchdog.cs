using System.Collections.Concurrent;
using MonitoringKantor.Service.Agent;
using MonitoringKantor.Service.Configuration;
using MonitoringKantor.Service.Session;

namespace MonitoringKantor.Service.Tests.Fakes;

/// <summary>
/// Fake implementation of IAgentWatchdog for unit testing.
/// Uses fake clock for deterministic time control.
/// </summary>
public sealed class FakeAgentWatchdog : IAgentWatchdog
{
    private readonly ConcurrentDictionary<int, TrackedAgent> _tracked = new();
    private readonly FakeClock _clock;
    private readonly RestartPolicyOptions _restartPolicy;
    private readonly ConcurrentDictionary<int, DateTimeOffset> _lastHeartbeatByPid = new();
    private bool _isRunning;

    public bool IsRunning => _isRunning;

    public FakeAgentWatchdog(FakeClock? clock = null, RestartPolicyOptions? restartPolicy = null, HeartbeatOptions? heartbeatOptions = null)
    {
        _clock = clock ?? new FakeClock();
        _restartPolicy = restartPolicy ?? new RestartPolicyOptions();
    }

    public Task RegisterAsync(
        AgentProcessInfo processInfo,
        SessionInfo sessionInfo,
        Func<SessionInfo, CancellationToken, Task<AgentProcessInfo>> launchFunc,
        CancellationToken cancellationToken = default)
    {
        _tracked[processInfo.ProcessId] = new TrackedAgent
        {
            ProcessInfo = processInfo,
            SessionInfo = sessionInfo,
            LaunchFunc = launchFunc,
            RestartCount = 0,
            LastRestartTime = _clock.UtcNow,
            RestartTimes = new List<DateTime>()
        };
        _isRunning = true;
        return Task.CompletedTask;
    }

    public Task UnregisterAsync(int processId, CancellationToken cancellationToken = default)
    {
        _tracked.TryRemove(processId, out _);
        if (_tracked.IsEmpty) _isRunning = false;
        return Task.CompletedTask;
    }

    public async Task CheckAndRestartAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var toRestart = new List<TrackedAgent>();

        foreach (var tracked in _tracked.Values)
        {
            if (tracked.ProcessInfo.HasExited)
            {
                toRestart.Add(tracked);
            }
        }

        foreach (var tracked in toRestart)
        {
            await TryRestartAsync(tracked, cancellationToken);
        }
    }

    private async Task TryRestartAsync(TrackedAgent tracked, CancellationToken cancellationToken)
    {
        var oneHourAgo = _clock.UtcNow.AddHours(-1);
        tracked.RestartTimes.RemoveAll(t => t < oneHourAgo);

        if (tracked.RestartTimes.Count >= _restartPolicy.MaxAttemptsPerHour)
        {
            tracked.MaxAttemptsReached = true;
            return;
        }

        var delay = CalculateBackoffDelay(tracked.RestartCount);
        await _clock.Delay(delay, cancellationToken);

        try
        {
            var newProcessInfo = await tracked.LaunchFunc(tracked.SessionInfo, cancellationToken);
            var newTracked = tracked.ProcessInfo.WithRestart(newProcessInfo.ProcessId, newProcessInfo.ProcessHandle);

            tracked.ProcessInfo = newTracked;
            tracked.RestartCount++;
            tracked.LastRestartTime = _clock.UtcNow;
            tracked.RestartTimes.Add(_clock.UtcNow);
            tracked.MaxAttemptsReached = false;
        }
        catch
        {
            tracked.LastRestartTime = _clock.UtcNow;
            tracked.ProcessInfo = tracked.ProcessInfo with { LastRestartTime = _clock.UtcNow };
            tracked.RestartTimes.Add(_clock.UtcNow);
        }
    }

    private TimeSpan CalculateBackoffDelay(int attempt)
    {
        var delay = TimeSpan.FromMilliseconds(_restartPolicy.BaseDelayMs * Math.Pow(_restartPolicy.BackoffMultiplier, attempt));
        var maxDelay = TimeSpan.FromMilliseconds(_restartPolicy.MaxDelayMs);

        if (delay > maxDelay) delay = maxDelay;

        var jitterRange = delay.TotalMilliseconds * _restartPolicy.JitterFactor;
        var jitter = (Random.Shared.NextDouble() * 2 - 1) * jitterRange;
        delay = delay.Add(TimeSpan.FromMilliseconds(jitter));

        return delay;
    }

    public IReadOnlyDictionary<int, AgentProcessInfo> GetTrackedProcesses()
    {
        return _tracked.ToDictionary(
            kvp => kvp.Key,
            kvp => kvp.Value.ProcessInfo);
    }

    public Task UpdateHeartbeatAsync(string sessionId, DateTimeOffset receivedAt, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var tracked in _tracked.Values)
        {
            if (tracked.ProcessInfo.SessionId.ToString() == sessionId)
            {
                _lastHeartbeatByPid[tracked.ProcessInfo.ProcessId] = receivedAt;
                break;
            }
        }

        return Task.CompletedTask;
    }

    public void AdvanceTime(TimeSpan amount)
    {
        _clock.Advance(amount);
    }

    public void Reset()
    {
        _tracked.Clear();
        _clock.Reset();
        _isRunning = false;
    }

    public void SetProcessExited(int processId, int exitCode = 0)
    {
        if (_tracked.TryGetValue(processId, out var tracked))
        {
            tracked.ProcessInfo.HasExited = true;
            tracked.ProcessInfo.ExitCode = exitCode;
        }
    }

    public int GetRestartCount(int processId)
    {
        return _tracked.TryGetValue(processId, out var tracked) ? tracked.RestartCount : -1;
    }

    public bool IsMaxAttemptsReached(int processId)
    {
        return _tracked.TryGetValue(processId, out var tracked) && tracked.MaxAttemptsReached;
    }

    private sealed class TrackedAgent
    {
        public required AgentProcessInfo ProcessInfo { get; set; }
        public required SessionInfo SessionInfo { get; init; }
        public required Func<SessionInfo, CancellationToken, Task<AgentProcessInfo>> LaunchFunc { get; init; }
        public int RestartCount { get; set; }
        public DateTime LastRestartTime { get; set; }
        public List<DateTime> RestartTimes { get; init; } = new();
        public bool MaxAttemptsReached { get; set; }
    }
}

/// <summary>
/// Fake clock for deterministic time control in tests.
/// </summary>
public sealed class FakeClock
{
    private DateTime _utcNow = DateTime.UtcNow;

    public DateTime UtcNow => _utcNow;

    public void Advance(TimeSpan amount) => _utcNow = _utcNow.Add(amount);

    public void Set(DateTime utcNow) => _utcNow = utcNow;

    public void Reset() => _utcNow = DateTime.UtcNow;

    public Task Delay(TimeSpan delay, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _utcNow = _utcNow.Add(delay);
        return Task.CompletedTask;
    }
}