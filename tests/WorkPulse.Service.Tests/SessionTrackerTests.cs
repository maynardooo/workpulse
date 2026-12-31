using Microsoft.Extensions.Logging.Abstractions;
using WorkPulse.Service.Session;
using Xunit;

namespace WorkPulse.Service.Tests;

/// <summary>
/// Pengujian kelas ASLI <see cref="SessionTracker"/> (H-T1): lifecycle,
/// fallback pembacaan cache, dan transisi cache sesi (Lock/Unlock/Logoff/
/// Disconnect) lewat seam tes internal — tanpa SessionWindow/WTS yang
/// Windows-only (user32.dll + wtsapi32.dll tidak ada di Linux).
///
/// Yang tetap tidak teruji di Linux dan ditutup fake (FakeSessionTracker di
/// WorkPulseWorkerTests): enumerasi WTS, GetActiveConsoleSessionId,
/// GetUserToken — ketiganya P/Invoke langsung.
/// </summary>
public sealed class SessionTrackerTests
{
    // SessionTracker dianotasi Windows-only; tes ini hanya memakai jalur
    // platform-agnostic + seam tes (tanpa SessionWindow, tanpa P/Invoke WTS).
#pragma warning disable CA1416

    private static SessionTracker CreateTracker()
        => new(NullLogger<SessionTracker>.Instance, createWindow: false, enumerateSessions: false);

    private static SessionInfo TestSession(int sessionId, SessionState state = SessionState.Active)
        => SessionInfo.Create(
            sessionId, "S-1-5-21-1000-1000-1000-1000", "TEST\\dell", state,
            isConsole: true, DateTime.UtcNow);

    [Fact]
    public async Task StartAsync_SetsIsRunning_StopAsync_ClearsIt()
    {
        await using var tracker = CreateTracker();

        Assert.False(tracker.IsRunning);
        await tracker.StartAsync();
        Assert.True(tracker.IsRunning);
        await tracker.StopAsync();
        Assert.False(tracker.IsRunning);
    }

    [Fact]
    public async Task StartAsync_IsIdempotent()
    {
        await using var tracker = CreateTracker();

        await tracker.StartAsync();
        await tracker.StartAsync();

        Assert.True(tracker.IsRunning);
        await tracker.StopAsync();
    }

    [Fact]
    public async Task StopAsync_BeforeStart_IsNoOp()
    {
        await using var tracker = CreateTracker();

        await tracker.StopAsync();

        Assert.False(tracker.IsRunning);
    }

    [Fact]
    public async Task Dispose_IsIdempotent()
    {
        var tracker = CreateTracker();
        await tracker.StartAsync();

        await tracker.DisposeAsync();
        await tracker.DisposeAsync();

        Assert.False(tracker.IsRunning);
    }

    [Fact]
    public async Task GetSessionAsync_Unknown_ReturnsNull()
    {
        await using var tracker = CreateTracker();
        await tracker.StartAsync();

        Assert.Null(await tracker.GetSessionAsync(9999));
    }

    [Fact]
    public async Task GetSessionTime_Unknown_FallsBackToUtcNow()
    {
        await using var tracker = CreateTracker();
        await tracker.StartAsync();

        var before = DateTime.UtcNow;
        var result = tracker.GetSessionTime(9999);
        var after = DateTime.UtcNow;

        Assert.InRange(result, before.AddSeconds(-1), after.AddSeconds(1));
    }

    [Fact]
    public async Task GetActiveConsoleSessionsAsync_WhenNone_ReturnsEmpty()
    {
        await using var tracker = CreateTracker();
        await tracker.StartAsync();

        var sessions = await tracker.GetActiveConsoleSessionsAsync();

        Assert.Empty(sessions);
    }

    [Fact]
    public async Task SessionChanged_LockUnlock_UpdatesCachedState()
    {
        await using var tracker = CreateTracker();
        await tracker.StartAsync();
        tracker.InjectSessionForTest(TestSession(2, SessionState.Active));

        var events = new List<SessionChangeEventArgs>();
        tracker.SessionChanged += (_, e) => events.Add(e);

        tracker.SimulateSessionChangeForTest(2, SessionChangeReason.Lock);
        var locked = await tracker.GetSessionAsync(2);
        Assert.NotNull(locked);
        Assert.Equal(SessionState.Idle, locked.State);

        tracker.SimulateSessionChangeForTest(2, SessionChangeReason.Unlock);
        var unlocked = await tracker.GetSessionAsync(2);
        Assert.NotNull(unlocked);
        Assert.Equal(SessionState.Active, unlocked.State);

        Assert.Equal(
            new[] { SessionChangeReason.Lock, SessionChangeReason.Unlock },
            events.Select(e => e.Reason));
        Assert.All(events, e => Assert.Equal(2, e.SessionId));
    }

    [Fact]
    public async Task SessionChanged_Logoff_RemovesCachedSession()
    {
        await using var tracker = CreateTracker();
        await tracker.StartAsync();
        tracker.InjectSessionForTest(TestSession(2));

        var events = new List<SessionChangeEventArgs>();
        tracker.SessionChanged += (_, e) => events.Add(e);

        tracker.SimulateSessionChangeForTest(2, SessionChangeReason.Logoff);

        Assert.Null(await tracker.GetSessionAsync(2));
        Assert.Single(events);
        Assert.Equal(SessionChangeReason.Logoff, events[0].Reason);
    }

    [Fact]
    public async Task SessionChanged_ConsoleDisconnect_RemovesCachedSession()
    {
        await using var tracker = CreateTracker();
        await tracker.StartAsync();
        tracker.InjectSessionForTest(TestSession(2));

        tracker.SimulateSessionChangeForTest(2, SessionChangeReason.ConsoleDisconnect);

        Assert.Null(await tracker.GetSessionAsync(2));
    }

    [Fact]
    public async Task SessionChanged_WhenNotRunning_IsIgnored()
    {
        await using var tracker = CreateTracker();
        tracker.InjectSessionForTest(TestSession(2, SessionState.Active));

        var events = new List<SessionChangeEventArgs>();
        tracker.SessionChanged += (_, e) => events.Add(e);

        // Belum StartAsync: callback harus diam (guard _isRunning).
        tracker.SimulateSessionChangeForTest(2, SessionChangeReason.Lock);

        var session = await tracker.GetSessionAsync(2);
        Assert.NotNull(session);
        Assert.Equal(SessionState.Active, session.State);
        Assert.Empty(events);
    }

    [Fact]
    public async Task SessionChanged_Logon_WithoutWts_DoesNotAddSessionButFiresEvent()
    {
        await using var tracker = CreateTracker();
        await tracker.StartAsync();

        var events = new List<SessionChangeEventArgs>();
        tracker.SessionChanged += (_, e) => events.Add(e);

        // Sesi 9999 tidak ada: RefreshSessionInfo gagal (tanpa WTS di Linux,
        // WTS gagal di Windows untuk sesi tak dikenal) dan ditelan — sesi
        // tidak masuk cache, tapi event tetap diteruskan ke subscriber.
        tracker.SimulateSessionChangeForTest(9999, SessionChangeReason.Logon);

        Assert.Null(await tracker.GetSessionAsync(9999));
        Assert.Single(events);
        Assert.Equal(SessionChangeReason.Logon, events[0].Reason);
        Assert.Equal(9999, events[0].SessionId);
    }

#pragma warning restore CA1416
}
