using FluentAssertions;
using MonitoringKantor.Service.Agent;
using MonitoringKantor.Service.Configuration;
using MonitoringKantor.Service.Session;
using MonitoringKantor.Service.Tests.Fakes;
using Xunit;

namespace MonitoringKantor.Service.Tests;

/// <summary>
/// Unit tests for IAgentWatchdog using FakeAgentWatchdog.
/// Tests process exit detection, restart backoff, max attempts/hour, graceful shutdown, cancellation.
/// </summary>
public class AgentWatchdogTests
{
    private readonly FakeClock _clock;
    private readonly RestartPolicyOptions _restartPolicy;
    private readonly FakeAgentWatchdog _watchdog;
    private readonly FakeAgentLauncher _launcher;

    public AgentWatchdogTests()
    {
        _clock = new FakeClock();
        _restartPolicy = new RestartPolicyOptions
        {
            BaseDelayMs = 1000,
            MaxDelayMs = 10000,
            MaxAttemptsPerHour = 5,
            BackoffMultiplier = 2.0,
            JitterFactor = 0.0
        };
        _watchdog = new FakeAgentWatchdog(_clock, _restartPolicy);
        _launcher = new FakeAgentLauncher();
    }

    [Fact]
    public async Task RegisterAsync_AddsProcessToTracking()
    {
        var session = CreateTestSession(1, "S-1-5-21-123", "DOMAIN\\user1");
        var processInfo = await _launcher.LaunchAgentAsync(session);
        await _watchdog.RegisterAsync(processInfo, session, _launcher.LaunchAgentAsync);
        _watchdog.GetTrackedProcesses().Should().ContainKey(processInfo.ProcessId);
        _watchdog.IsRunning.Should().BeTrue();
    }

    [Fact]
    public async Task UnregisterAsync_RemovesProcessFromTracking()
    {
        var session = CreateTestSession(1, "S-1-5-21-123", "DOMAIN\\user1");
        var processInfo = await _launcher.LaunchAgentAsync(session);
        await _watchdog.RegisterAsync(processInfo, session, _launcher.LaunchAgentAsync);
        await _watchdog.UnregisterAsync(processInfo.ProcessId);
        _watchdog.GetTrackedProcesses().Should().NotContainKey(processInfo.ProcessId);
        _watchdog.IsRunning.Should().BeFalse();
    }

    [Fact]
    public async Task CheckAndRestartAsync_ProcessExited_RestartsProcess()
    {
        var session = CreateTestSession(1, "S-1-5-21-123", "DOMAIN\\user1");
        var processInfo = await _launcher.LaunchAgentAsync(session);
        await _watchdog.RegisterAsync(processInfo, session, _launcher.LaunchAgentAsync);
        _watchdog.SetProcessExited(processInfo.ProcessId);
        await _watchdog.CheckAndRestartAsync();
        var tracked = _watchdog.GetTrackedProcesses()[processInfo.ProcessId];
        tracked.ProcessId.Should().NotBe(processInfo.ProcessId);
        tracked.RestartCount.Should().Be(1);
        _watchdog.GetRestartCount(processInfo.ProcessId).Should().Be(1);
    }

    [Fact]
    public async Task CheckAndRestartAsync_ProcessAlive_DoesNotRestart()
    {
        var session = CreateTestSession(1, "S-1-5-21-123", "DOMAIN\\user1");
        var processInfo = await _launcher.LaunchAgentAsync(session);
        await _watchdog.RegisterAsync(processInfo, session, _launcher.LaunchAgentAsync);
        await _watchdog.CheckAndRestartAsync();
        var tracked = _watchdog.GetTrackedProcesses()[processInfo.ProcessId];
        tracked.ProcessId.Should().Be(processInfo.ProcessId);
        tracked.RestartCount.Should().Be(0);
    }

    [Fact]
    public async Task CheckAndRestartAsync_MultipleRestarts_AppliesExponentialBackoff()
    {
        var session = CreateTestSession(1, "S-1-5-21-123", "DOMAIN\\user1");
        var processInfo = await _launcher.LaunchAgentAsync(session);
        await _watchdog.RegisterAsync(processInfo, session, _launcher.LaunchAgentAsync);
        _watchdog.SetProcessExited(processInfo.ProcessId);
        await _watchdog.CheckAndRestartAsync();
        var firstRestartTime = _clock.UtcNow;
        _watchdog.SetProcessExited(_watchdog.GetTrackedProcesses().Keys.First());
        await _watchdog.CheckAndRestartAsync();
        var secondRestartTime = _clock.UtcNow;
        var firstDelay = firstRestartTime - _clock.UtcNow.Add(-TimeSpan.FromMilliseconds(_restartPolicy.BaseDelayMs));
        var secondDelay = secondRestartTime - firstRestartTime;
        secondDelay.Should().BeGreaterThan(firstDelay);
    }

    [Fact]
    public async Task CheckAndRestartAsync_MaxAttemptsPerHour_StopsRestarting()
    {
        _restartPolicy.MaxAttemptsPerHour = 2;
        var session = CreateTestSession(1, "S-1-5-21-123", "DOMAIN\\user1");
        var processInfo = await _launcher.LaunchAgentAsync(session);
        await _watchdog.RegisterAsync(processInfo, session, _launcher.LaunchAgentAsync);
        _watchdog.SetProcessExited(processInfo.ProcessId);
        await _watchdog.CheckAndRestartAsync();
        _watchdog.SetProcessExited(_watchdog.GetTrackedProcesses().Keys.First());
        await _watchdog.CheckAndRestartAsync();
        _watchdog.SetProcessExited(_watchdog.GetTrackedProcesses().Keys.First());
        await _watchdog.CheckAndRestartAsync();
        _watchdog.IsMaxAttemptsReached(_watchdog.GetTrackedProcesses().Keys.First()).Should().BeTrue();
    }

    [Fact]
    public async Task CheckAndRestartAsync_RestartTimesOlderThanOneHour_NotCounted()
    {
        _restartPolicy.MaxAttemptsPerHour = 2;
        var session = CreateTestSession(1, "S-1-5-21-123", "DOMAIN\\user1");
        var processInfo = await _launcher.LaunchAgentAsync(session);
        await _watchdog.RegisterAsync(processInfo, session, _launcher.LaunchAgentAsync);
        _watchdog.SetProcessExited(processInfo.ProcessId);
        await _watchdog.CheckAndRestartAsync();
        _clock.Advance(TimeSpan.FromHours(1).Add(TimeSpan.FromMinutes(1)));
        _watchdog.SetProcessExited(_watchdog.GetTrackedProcesses().Keys.First());
        await _watchdog.CheckAndRestartAsync();
        _watchdog.IsMaxAttemptsReached(_watchdog.GetTrackedProcesses().Keys.First()).Should().BeFalse();
    }

    [Fact]
    public async Task CheckAndRestartAsync_LaunchFails_RecordsFailureAndRetries()
    {
        var session = CreateTestSession(1, "S-1-5-21-123", "DOMAIN\\user1");
        var processInfo = await _launcher.LaunchAgentAsync(session);
        await _watchdog.RegisterAsync(processInfo, session, _launcher.LaunchAgentAsync);
        _launcher.ShouldFailLaunch = true;
        _watchdog.SetProcessExited(processInfo.ProcessId);
        await _watchdog.CheckAndRestartAsync();
        var tracked = _watchdog.GetTrackedProcesses()[processInfo.ProcessId];
        tracked.RestartCount.Should().Be(0);
        tracked.LastRestartTime.Should().BeCloseTo(_clock.UtcNow, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task CheckAndRestartAsync_CancellationToken_RespectsCancellation()
    {
        var session = CreateTestSession(1, "S-1-5-21-123", "DOMAIN\\user1");
        var processInfo = await _launcher.LaunchAgentAsync(session);
        await _watchdog.RegisterAsync(processInfo, session, _launcher.LaunchAgentAsync);
        _watchdog.SetProcessExited(processInfo.ProcessId);
        var cts = new CancellationTokenSource();
        cts.Cancel();
        var act = async () => await _watchdog.CheckAndRestartAsync(cts.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task GetTrackedProcesses_ReturnsReadOnlySnapshot()
    {
        var session = CreateTestSession(1, "S-1-5-21-123", "DOMAIN\\user1");
        var processInfo = await _launcher.LaunchAgentAsync(session);
        await _watchdog.RegisterAsync(processInfo, session, _launcher.LaunchAgentAsync);
        var snapshot = _watchdog.GetTrackedProcesses();
        snapshot.Should().ContainKey(processInfo.ProcessId);
        snapshot.Should().BeAssignableTo<IReadOnlyDictionary<int, AgentProcessInfo>>();
    }

    [Fact]
    public void AdvanceTime_AdvancesFakeClock()
    {
        var before = _clock.UtcNow;
        _watchdog.AdvanceTime(TimeSpan.FromSeconds(10));
        var after = _clock.UtcNow;
        after.Should().Be(before.Add(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task Reset_ClearsAllState()
    {
        var session = CreateTestSession(1, "S-1-5-21-123", "DOMAIN\\user1");
        var processInfo = await _launcher.LaunchAgentAsync(session);
        await _watchdog.RegisterAsync(processInfo, session, _launcher.LaunchAgentAsync);
        _watchdog.Reset();
        _watchdog.GetTrackedProcesses().Should().BeEmpty();
        _watchdog.IsRunning.Should().BeFalse();
    }

    private static SessionInfo CreateTestSession(int sessionId, string userSid, string userName, nint userToken = 0)
        => SessionInfo.Create(sessionId, userSid, userName, SessionState.Active, true, DateTime.UtcNow, userToken == 0 ? (nint)0x1234 : userToken);
}
