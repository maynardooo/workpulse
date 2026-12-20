using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging;
using WorkPulse.Core.Collection;
using WorkPulse.Core.Domain;
using WorkPulse.Core.Storage;
using Xunit;

namespace WorkPulse.Service.Tests;

public sealed class FakeClock : IClock
{
    public DateTimeOffset Now { get; set; }
    public FakeClock(DateTimeOffset now) => Now = now;
}

public sealed class StateMachineTests
{
    [Fact]
    public void BootLoginScreen_ToLogon_ToActiveApp_TimelineIsContinuous()
    {
        var writer = new MockJsonLStateWriter();
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 21, 7, 58, 0, TimeSpan.FromHours(7)));
        var machine = new WorkPulse.Service.StateMachine(writer, clock, new TestLogger());

        machine.StartBootLoginScreen();

        var logonTime = new DateTimeOffset(2026, 12, 21, 7, 59, 0, TimeSpan.FromHours(7));
        machine.OnUserLogon(logonTime);

        var appChange = new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.FromHours(7));
        machine.ApplyAgentEvent(appChange, ComputerState.ActiveApp, "chrome.exe", "Google Chrome");

        var transitions = writer.Transitions;
        Assert.Equal(2, transitions.Count);

        // BootLoginScreen: 7:58 → 7:59
        var t1 = transitions.ElementAt(0);
        Assert.Equal(ComputerState.BootLoginScreen, t1.State);
        Assert.Equal(new DateTimeOffset(2026, 12, 21, 7, 58, 0, TimeSpan.FromHours(7)), t1.Start);
        Assert.Equal(logonTime, t1.End);
        Assert.Equal(60, t1.Dur);

        // ActiveApp: 7:59 → 8:00
        var t2 = transitions.ElementAt(1);
        Assert.Equal(ComputerState.ActiveApp, t2.State);
        Assert.Equal(logonTime, t2.Start);
        Assert.Equal(appChange, t2.End);
        Assert.Equal(60, t2.Dur);

        // Continuity: end of t1 = start of t2
        Assert.Equal(t1.End, t2.Start);
    }

    [Fact]
    public void ActiveApp_ToLocked_ToActiveApp_TimelineIsContinuous()
    {
        var writer = new MockJsonLStateWriter();
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.FromHours(7)));
        var machine = new WorkPulse.Service.StateMachine(writer, clock, new TestLogger());

        machine.StartBootLoginScreen();
        machine.OnUserLogon(clock.Now);
        machine.ApplyAgentEvent(clock.Now.AddMinutes(1), ComputerState.ActiveApp, "chrome.exe", "Google Chrome");

        var lockTime = clock.Now.AddMinutes(5);
        machine.OnScreenLocked(lockTime);

        var unlockTime = clock.Now.AddMinutes(10);
        machine.OnScreenUnlocked(unlockTime);

        var transitions = writer.Transitions;
        Assert.Equal(3, transitions.Count);

        // ActiveApp: 8:01 → 8:05
        var tActiveBeforeLock = transitions[1];
        Assert.Equal(ComputerState.ActiveApp, tActiveBeforeLock.State);
        Assert.Equal(clock.Now.AddMinutes(1), tActiveBeforeLock.Start);
        Assert.Equal(lockTime, tActiveBeforeLock.End);

        // Locked: 8:05 → 8:10
        var tLocked = transitions[2];
        Assert.Equal(ComputerState.Locked, tLocked.State);
        Assert.Equal(lockTime, tLocked.Start);
        Assert.Equal(unlockTime, tLocked.End);

        // Continuity check
        for (int i = 1; i < transitions.Count; i++)
        {
            Assert.Equal(transitions[i - 1].End, transitions[i].Start);
        }
    }

    [Fact]
    public void ActiveApp_ToSleep_ToWake_TimelineIsContinuous()
    {
        var writer = new MockJsonLStateWriter();
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.FromHours(7)));
        var machine = new WorkPulse.Service.StateMachine(writer, clock, new TestLogger());

        machine.StartBootLoginScreen();
        machine.OnUserLogon(clock.Now);
        machine.ApplyAgentEvent(clock.Now.AddMinutes(1), ComputerState.ActiveApp, "chrome.exe", "Google Chrome");

        var sleepTime = clock.Now.AddMinutes(5);
        machine.OnSystemSleep(sleepTime);

        var wakeTime = clock.Now.AddMinutes(10);
        machine.OnSystemWake(wakeTime);

        var transitions = writer.Transitions;
        Assert.Equal(3, transitions.Count);

        // SleepHibernate: 8:05 → 8:10
        var tSleep = transitions[2];
        Assert.Equal(ComputerState.SleepHibernate, tSleep.State);
        Assert.Equal(sleepTime, tSleep.Start);
        Assert.Equal(wakeTime, tSleep.End);

        // Continuity
        for (int i = 1; i < transitions.Count; i++)
        {
            Assert.Equal(transitions[i - 1].End, transitions[i].Start);
        }
    }

    [Fact]
    public async Task Shutdown_WritesShutdownTransition()
    {
        var writer = new MockJsonLStateWriter();
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 21, 17, 0, 0, TimeSpan.FromHours(7)));
        var machine = new WorkPulse.Service.StateMachine(writer, clock, new TestLogger());

        machine.StartBootLoginScreen();
        machine.OnUserLogon(clock.Now);

        var shutdownTime = clock.Now.AddHours(9);
        await machine.OnSystemShutdownAsync(shutdownTime);

        var last = writer.Transitions[^1];
        Assert.Equal(ComputerState.Shutdown, last.State);
        Assert.Equal("SYSTEM", last.App);
        Assert.Equal("System Shutdown", last.Title);
        Assert.Equal(0, last.Dur);
    }

    private sealed class TestLogger : ILogger<WorkPulse.Service.StateMachine>
    {
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null!;
        public bool IsEnabled(LogLevel logLevel) => false;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) { }
    }
}