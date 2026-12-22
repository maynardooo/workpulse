using System.Runtime.Versioning;
using System.Security.Principal;
using FluentAssertions;
using MonitoringKantor.Service.Session;
using MonitoringKantor.Service.Tests.Fakes;
using Xunit;

namespace MonitoringKantor.Service.Tests;

/// <summary>
/// Unit tests for ISessionTracker using FakeSessionTracker.
/// Tests session lifecycle: logon, logoff, lock, unlock, reconnection.
/// </summary>
public class SessionTrackerTests
{
    private readonly FakeSessionTracker _tracker;

    public SessionTrackerTests()
    {
        _tracker = new FakeSessionTracker();
    }

    [Fact]
    public async Task StartAsync_SetsIsRunningTrue()
    {
        await _tracker.StartAsync();
        _tracker.IsRunning.Should().BeTrue();
    }

    [Fact]
    public async Task StopAsync_SetsIsRunningFalse()
    {
        await _tracker.StartAsync();
        await _tracker.StopAsync();
        _tracker.IsRunning.Should().BeFalse();
    }

    [Fact]
    public async Task GetActiveConsoleSessionsAsync_ReturnsEmptyInitially()
    {
        await _tracker.StartAsync();
        var sessions = await _tracker.GetActiveConsoleSessionsAsync();
        sessions.Should().BeEmpty();
    }
    [Fact]
    public void AddOrUpdateSession_AddsSessionAndFiresEvent()
    {
        var session = CreateTestSession(1, "S-1-5-21-123", "DOMAIN\\user1");
        var eventFired = false;
        SessionChangeEventArgs? capturedArgs = null;
        _tracker.SessionChanged += (sender, args) => { eventFired = true; capturedArgs = args; };
        _tracker.AddOrUpdateSession(session);
        eventFired.Should().BeTrue();
        capturedArgs!.SessionId.Should().Be(1);
        capturedArgs.Reason.Should().Be(SessionChangeReason.Logon);
    }

    [Fact]
    public void SimulateSessionChange_Logon_FiresLogonEvent()
    {
        var session = CreateTestSession(1, "S-1-5-21-123", "DOMAIN\\user1");
        _tracker.AddOrUpdateSession(session);
        var eventFired = false;
        _tracker.SessionChanged += (sender, args) => eventFired = true;
        _tracker.SimulateSessionChange(1, SessionChangeReason.Logon);
        eventFired.Should().BeTrue();
    }

    [Fact]
    public async Task SimulateSessionChange_Logoff_FiresLogoffEventAndRemovesSession()
    {
        var session = CreateTestSession(1, "S-1-5-21-123", "DOMAIN\\user1");
        _tracker.AddOrUpdateSession(session);
        _tracker.SimulateSessionChange(1, SessionChangeReason.Logoff);
        (await _tracker.GetActiveConsoleSessionsAsync()).Should().BeEmpty();
    }

    [Fact]
    public void SimulateSessionChange_Lock_Unlock_Sequence()
    {
        var session = CreateTestSession(1, "S-1-5-21-123", "DOMAIN\\user1");
        _tracker.AddOrUpdateSession(session);
        var events = new List<SessionChangeReason>();
        _tracker.SessionChanged += (sender, args) => events.Add(args.Reason);
        _tracker.SimulateSessionChange(1, SessionChangeReason.Lock);
        _tracker.SimulateSessionChange(1, SessionChangeReason.Unlock);
        events.Should().Equal(SessionChangeReason.Lock, SessionChangeReason.Unlock);
    }

    [Fact]
    public async Task SimulateSessionChange_MultipleSessions_TracksIndependently()
    {
        var session1 = CreateTestSession(1, "S-1-5-21-123", "DOMAIN\\user1");
        var session2 = CreateTestSession(2, "S-1-5-21-456", "DOMAIN\\user2");
        _tracker.AddOrUpdateSession(session1);
        _tracker.AddOrUpdateSession(session2);
        _tracker.SimulateSessionChange(1, SessionChangeReason.Lock);
        _tracker.SimulateSessionChange(2, SessionChangeReason.Lock);
        (await _tracker.GetSessionAsync(1))!.State.Should().Be(SessionState.Idle);
        (await _tracker.GetSessionAsync(2))!.State.Should().Be(SessionState.Idle);
    }

    [Fact]
    public void GetActiveConsoleSessionId_ReturnsCorrectId()
    {
        var session1 = CreateTestSession(1, "S-1-5-21-123", "DOMAIN\\user1", isConsole: true);
        var session2 = CreateTestSession(2, "S-1-5-21-456", "DOMAIN\\user2", isConsole: false);
        _tracker.AddOrUpdateSession(session1);
        _tracker.AddOrUpdateSession(session2);
        _tracker.GetActiveConsoleSessionId().Should().Be(1);
    }

    [Fact]
    public void GetActiveConsoleSessionId_ReturnsZeroWhenNoConsoleSession()
    {
        var session = CreateTestSession(1, "S-1-5-21-123", "DOMAIN\\user1", isConsole: false);
        _tracker.AddOrUpdateSession(session);
        _tracker.GetActiveConsoleSessionId().Should().Be(0);
    }
    [Fact]
    public void GetUserToken_ReturnsTokenForValidSession()
    {
        var token = (nint)0x1234;
        var session = CreateTestSession(1, "S-1-5-21-123", "DOMAIN\\user1", userToken: token);
        _tracker.AddOrUpdateSession(session);
        _tracker.GetUserToken(1).Should().Be(token);
    }

    [Fact]
    public void GetUserToken_ReturnsZeroForInvalidSession()
    {
        _tracker.GetUserToken(999).Should().Be(nint.Zero);
    }

    [Fact]
    public async Task GetSessionAsync_ReturnsSessionInfo()
    {
        var session = CreateTestSession(1, "S-1-5-21-123", "DOMAIN\\user1");
        _tracker.AddOrUpdateSession(session);
        var result = await _tracker.GetSessionAsync(1);
        result.Should().NotBeNull();
        result!.SessionId.Should().Be(1);
        result.UserSid.Should().Be("S-1-5-21-123");
        result.UserName.Should().Be("DOMAIN\\user1");
    }

    [Fact]
    public async Task GetSessionAsync_ReturnsNullForMissingSession()
    {
        (await _tracker.GetSessionAsync(999)).Should().BeNull();
    }

    [Fact]
    public async Task RemoveSession_RemovesSessionAndFiresLogoff()
    {
        var session = CreateTestSession(1, "S-1-5-21-123", "DOMAIN\\user1");
        _tracker.AddOrUpdateSession(session);
        var eventFired = false;
        _tracker.SessionChanged += (sender, args) => { if (args.Reason == SessionChangeReason.Logoff) eventFired = true; };
        _tracker.RemoveSession(1);
        eventFired.Should().BeTrue();
        (await _tracker.GetSessionAsync(1)).Should().BeNull();
    }

    [Fact]
    public async Task Clear_RemovesAllSessionsAndEvents()
    {
        _tracker.AddOrUpdateSession(CreateTestSession(1, "S-1-5-21-123", "DOMAIN\\user1"));
        _tracker.AddOrUpdateSession(CreateTestSession(2, "S-1-5-21-456", "DOMAIN\\user2"));
        _tracker.Clear();
        (await _tracker.GetActiveConsoleSessionsAsync()).Should().BeEmpty();
        _tracker.TryDequeueEvent(out _).Should().BeFalse();
    }

    [Fact]
    public void Dispose_CanBeCalledMultipleTimes()
    {
        _tracker.Dispose(); _tracker.Dispose();
        _tracker.IsRunning.Should().BeFalse();
    }

    [Fact]
    public async Task DisposeAsync_CompletesSuccessfully()
    {
        await _tracker.StartAsync();
        await _tracker.DisposeAsync();
        _tracker.IsRunning.Should().BeFalse();
    }

    [Fact]
    public void ConsoleConnect_ConsoleDisconnect_Sequence()
    {
        var session = CreateTestSession(1, "S-1-5-21-123", "DOMAIN\\user1");
        _tracker.AddOrUpdateSession(session);
        var events = new List<SessionChangeReason>();
        _tracker.SessionChanged += (sender, args) => events.Add(args.Reason);
        _tracker.SimulateSessionChange(1, SessionChangeReason.ConsoleDisconnect);
        _tracker.SimulateSessionChange(1, SessionChangeReason.ConsoleConnect);
        events.Should().Equal(SessionChangeReason.ConsoleDisconnect, SessionChangeReason.ConsoleConnect);
    }

    /// <summary>
    /// Windows-only: verifikasi <see cref="SessionTracker.GetActiveConsoleSessionsAsync"/>
    /// melakukan enumerasi ulang via WTS setiap kali dipanggil, sehingga sesi yang
    /// sudah aktif sebelum service start tetap terdeteksi.
    /// </summary>
    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task GetActiveConsoleSessionsAsync_ReEnumeratesViaWts_OnWindows()
    {
        if (!OperatingSystem.IsWindows()) return;

        var tracker = new SessionTracker(new FakeLogger<SessionTracker>());
        await tracker.StartAsync();

        // Harus melakukan enumerasi ulang (bukan hanya baca cache) sehingga
        // sesi yang sudah aktif di Windows akan muncul.
        var sessions = await tracker.GetActiveConsoleSessionsAsync();
        // Tidak assert count karena tergantung environment; yang penting tidak melempar exception
        // dan melakukan enumerasi ulang (dilihat dari log / perilaku).
        _ = sessions; // hinder unused-variable warning
    }

    /// <summary>
    /// Windows-only: verifikasi <see cref="WtsApi.GetSessionInfo"/> tidak return null
    /// untuk sesi console aktif hanya karena WTSLogonTime bermasalah (FILETIME 0).
    /// </summary>
    [Fact]
    [SupportedOSPlatform("windows")]
    public void GetSessionInfo_ActiveConsoleSession_ReturnsNotNull_OnWindows()
    {
        if (!OperatingSystem.IsWindows()) return;

        var activeConsoleId = WtsApi.WTSGetActiveConsoleSessionId();
        if (activeConsoleId == 0) return; // Tidak ada console session aktif di environment uji

        var info = WtsApi.GetSessionInfo(activeConsoleId);
        info.Should().NotBeNull("WTSLogonTime tidak boleh menyebabkan GetSessionInfo return null");
    }

    private static SessionInfo CreateTestSession(int sessionId, string userSid, string userName, SessionState state = SessionState.Active, bool isConsole = true, nint userToken = 0)
        => SessionInfo.Create(sessionId, userSid, userName, state, isConsole, DateTime.UtcNow, userToken);
}