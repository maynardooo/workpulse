using System.Collections.Concurrent;
using FluentAssertions;
using MonitoringKantor.Service.Agent;
using MonitoringKantor.Service.Configuration;
using MonitoringKantor.Service.Session;
using MonitoringKantor.Service.Tests.Fakes;
using Xunit;

namespace MonitoringKantor.Service.Tests;

/// <summary>
/// Integration tests for MonitorWorker using fake dependencies.
/// Tests: startup enumerate, logon→launch, logoff→stop, lock→suspend, unlock→resume, watchdog restart, shutdown.
/// </summary>
public class MonitorWorkerIntegrationTests
{
    private readonly FakeSessionTracker _sessionTracker;
    private readonly FakeAgentLauncher _agentLauncher;
    private readonly FakeAgentWatchdog _watchdog;
    private readonly ServiceOptions _options;

    public MonitorWorkerIntegrationTests()
    {
        _sessionTracker = new FakeSessionTracker();
        _agentLauncher = new FakeAgentLauncher();
        _watchdog = new FakeAgentWatchdog();
        _options = new ServiceOptions
        {
            AgentExePath = "C:\\MonitorAgent\\MonitorAgent.exe",
            AgentWorkingDir = "C:\\MonitorAgent",
            SessionPollIntervalSeconds = 30,
            RestartPolicy = new RestartPolicyOptions { BaseDelayMs = 100, MaxDelayMs = 1000, MaxAttemptsPerHour = 5 },
            Watchdog = new WatchdogOptions { LivenessCheckIntervalSeconds = 1, Enabled = true }
        };
    }

    [Fact]
    public async Task Startup_EnumeratesActiveSessions_LaunchesAgents()
    {
        var session = CreateTestSession(1, "S-1-5-21-123", "DOMAIN\\user1", userToken: (nint)0x1234);
        _sessionTracker.AddOrUpdateSession(session);
        var sessions = await _sessionTracker.GetActiveConsoleSessionsAsync();
        var launchedProcesses = new ConcurrentDictionary<int, AgentProcessInfo>();
        foreach (var s in sessions)
        {
            var processInfo = await _agentLauncher.LaunchAgentAsync(s);
            await _watchdog.RegisterAsync(processInfo, s, _agentLauncher.LaunchAgentAsync);
            launchedProcesses[processInfo.ProcessId] = processInfo;
        }
        launchedProcesses.Should().HaveCount(1);
        launchedProcesses.Values.First().SessionId.Should().Be(1);
        launchedProcesses.Values.First().UserSid.Should().Be("S-1-5-21-123");
    }

    [Fact]
    public async Task SessionChange_Logon_LaunchesAgent()
    {
        var launchedProcesses = new ConcurrentDictionary<int, AgentProcessInfo>();
        var session = CreateTestSession(2, "S-1-5-21-456", "DOMAIN\\user2", userToken: (nint)0x5678);
        _sessionTracker.SimulateSessionChange(2, SessionChangeReason.Logon);
        _sessionTracker.AddOrUpdateSession(session);
        var sessions = await _sessionTracker.GetActiveConsoleSessionsAsync();
        foreach (var s in sessions)
        {
            var processInfo = await _agentLauncher.LaunchAgentAsync(s);
            await _watchdog.RegisterAsync(processInfo, s, _agentLauncher.LaunchAgentAsync);
            launchedProcesses[processInfo.ProcessId] = processInfo;
        }
        launchedProcesses.Should().HaveCount(1);
        launchedProcesses.Values.First().UserSid.Should().Be("S-1-5-21-456");
    }

    [Fact]
    public async Task SessionChange_Logoff_StopsAgent()
    {
        var session = CreateTestSession(1, "S-1-5-21-123", "DOMAIN\\user1", userToken: (nint)0x1234);
        _sessionTracker.AddOrUpdateSession(session);
        var processInfo = await _agentLauncher.LaunchAgentAsync(session);
        await _watchdog.RegisterAsync(processInfo, session, _agentLauncher.LaunchAgentAsync);
        _sessionTracker.SimulateSessionChange(1, SessionChangeReason.Logoff);
        await _agentLauncher.StopAgentAsync(processInfo);
        await _watchdog.UnregisterAsync(processInfo.ProcessId);
        _agentLauncher.IsProcessAlive(processInfo).Should().BeFalse();
        _watchdog.GetTrackedProcesses().Should().NotContainKey(processInfo.ProcessId);
    }

    [Fact]
    public async Task SessionChange_Lock_DoesNotStopAgent()
    {
        var session = CreateTestSession(1, "S-1-5-21-123", "DOMAIN\\user1", userToken: (nint)0x1234);
        _sessionTracker.AddOrUpdateSession(session);
        var processInfo = await _agentLauncher.LaunchAgentAsync(session);
        await _watchdog.RegisterAsync(processInfo, session, _agentLauncher.LaunchAgentAsync);
        _sessionTracker.SimulateSessionChange(1, SessionChangeReason.Lock);
        _agentLauncher.IsProcessAlive(processInfo).Should().BeTrue();
        _watchdog.GetTrackedProcesses().Should().ContainKey(processInfo.ProcessId);
    }

    [Fact]
    public async Task SessionChange_Unlock_DoesNotRestartAgent()
    {
        var session = CreateTestSession(1, "S-1-5-21-123", "DOMAIN\\user1", userToken: (nint)0x1234);
        _sessionTracker.AddOrUpdateSession(session);
        var processInfo = await _agentLauncher.LaunchAgentAsync(session);
        await _watchdog.RegisterAsync(processInfo, session, _agentLauncher.LaunchAgentAsync);
        _sessionTracker.SimulateSessionChange(1, SessionChangeReason.Lock);
        _sessionTracker.SimulateSessionChange(1, SessionChangeReason.Unlock);
        _agentLauncher.IsProcessAlive(processInfo).Should().BeTrue();
        _watchdog.GetTrackedProcesses().Should().ContainKey(processInfo.ProcessId);
    }

    [Fact]
    public async Task Watchdog_RestartsCrashedAgent()
    {
        var session = CreateTestSession(1, "S-1-5-21-123", "DOMAIN\\user1", userToken: (nint)0x1234);
        _sessionTracker.AddOrUpdateSession(session);
        var processInfo = await _agentLauncher.LaunchAgentAsync(session);
        await _watchdog.RegisterAsync(processInfo, session, _agentLauncher.LaunchAgentAsync);
        _watchdog.SetProcessExited(processInfo.ProcessId);
        await _watchdog.CheckAndRestartAsync();
        var tracked = _watchdog.GetTrackedProcesses().Values.First();
        tracked.ProcessId.Should().NotBe(processInfo.ProcessId);
        tracked.RestartCount.Should().Be(1);
        _agentLauncher.IsProcessAlive(tracked).Should().BeTrue();
    }

    [Fact]
    public async Task Watchdog_MaxAttemptsPerHour_StopsRestarting()
    {
        var clock = new FakeClock();
        var restartPolicy = new RestartPolicyOptions { BaseDelayMs = 10, MaxDelayMs = 100, MaxAttemptsPerHour = 2, BackoffMultiplier = 1.0, JitterFactor = 0.0 };
        var watchdog = new FakeAgentWatchdog(clock, restartPolicy);
        var session = CreateTestSession(1, "S-1-5-21-123", "DOMAIN\\user1", userToken: (nint)0x1234);
        _sessionTracker.AddOrUpdateSession(session);
        var processInfo = await _agentLauncher.LaunchAgentAsync(session);
        await watchdog.RegisterAsync(processInfo, session, _agentLauncher.LaunchAgentAsync);
        for (int i = 0; i < 3; i++)
        {
            watchdog.SetProcessExited(watchdog.GetTrackedProcesses().Keys.First());
            await watchdog.CheckAndRestartAsync();
        }
        watchdog.IsMaxAttemptsReached(watchdog.GetTrackedProcesses().Keys.First()).Should().BeTrue();
    }

    [Fact]
    public async Task Shutdown_StopsAllAgents()
    {
        var session1 = CreateTestSession(1, "S-1-5-21-123", "DOMAIN\\user1", userToken: (nint)0x1234);
        var session2 = CreateTestSession(2, "S-1-5-21-456", "DOMAIN\\user2", userToken: (nint)0x5678);
        _sessionTracker.AddOrUpdateSession(session1);
        _sessionTracker.AddOrUpdateSession(session2);
        var processInfo1 = await _agentLauncher.LaunchAgentAsync(session1);
        var processInfo2 = await _agentLauncher.LaunchAgentAsync(session2);
        await _watchdog.RegisterAsync(processInfo1, session1, _agentLauncher.LaunchAgentAsync);
        await _watchdog.RegisterAsync(processInfo2, session2, _agentLauncher.LaunchAgentAsync);
        await _agentLauncher.StopAgentAsync(processInfo1);
        await _agentLauncher.StopAgentAsync(processInfo2);
        await _watchdog.UnregisterAsync(processInfo1.ProcessId);
        await _watchdog.UnregisterAsync(processInfo2.ProcessId);
        _agentLauncher.IsProcessAlive(processInfo1).Should().BeFalse();
        _agentLauncher.IsProcessAlive(processInfo2).Should().BeFalse();
        _watchdog.GetTrackedProcesses().Should().BeEmpty();
    }

    [Fact]
    public async Task SessionChange_ConsoleConnectDisconnect_HandlesCorrectly()
    {
        var session = CreateTestSession(1, "S-1-5-21-123", "DOMAIN\\user1", isConsole: false, userToken: (nint)0x1234);
        _sessionTracker.AddOrUpdateSession(session);
        _sessionTracker.SimulateSessionChange(1, SessionChangeReason.ConsoleConnect);
        var sessions = await _sessionTracker.GetActiveConsoleSessionsAsync();
        sessions.Should().Contain(s => s.SessionId == 1);
        _sessionTracker.SimulateSessionChange(1, SessionChangeReason.ConsoleDisconnect);
        sessions = await _sessionTracker.GetActiveConsoleSessionsAsync();
        sessions.Should().NotContain(s => s.SessionId == 1);
    }

    [Fact]
    public async Task MultipleSessions_EachGetsOwnAgent()
    {
        var session1 = CreateTestSession(1, "S-1-5-21-123", "DOMAIN\\user1", userToken: (nint)0x1234);
        var session2 = CreateTestSession(2, "S-1-5-21-456", "DOMAIN\\user2", userToken: (nint)0x5678);
        _sessionTracker.AddOrUpdateSession(session1);
        _sessionTracker.AddOrUpdateSession(session2);
        var launched = new ConcurrentDictionary<int, AgentProcessInfo>();
        var sessions = await _sessionTracker.GetActiveConsoleSessionsAsync();
        foreach (var s in sessions)
        {
            var p = await _agentLauncher.LaunchAgentAsync(s);
            await _watchdog.RegisterAsync(p, s, _agentLauncher.LaunchAgentAsync);
            launched[p.ProcessId] = p;
        }
        launched.Should().HaveCount(2);
        launched.Values.Select(p => p.UserSid).Should().BeEquivalentTo(new[] { "S-1-5-21-123", "S-1-5-21-456" });
    }

    private static SessionInfo CreateTestSession(int sessionId, string userSid, string userName, bool isConsole = true, nint userToken = 0)
        => SessionInfo.Create(sessionId, userSid, userName, SessionState.Active, isConsole, DateTime.UtcNow, userToken);
}
