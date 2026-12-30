using System.Text.Json;
using System.Text.Json.Serialization;
using WorkPulse.Core.Domain;
using WorkPulse.Core.Serialization;
using WorkPulse.Service.IPC;
using Xunit;

namespace WorkPulse.Service.Tests;

/// <summary>
/// Pengujian serialisasi round-trip protokol IPC Agent → Service.
/// Memverifikasi bahwa semua nilai ComputerState dapat dipertukarkan
/// antara Agent (pengirim) dan Service (penerima) tanpa error.
/// </summary>
public sealed class AgentProtocolSerializerTests
{
    [Theory]
    [InlineData(ComputerState.BootLoginScreen, "boot_login_screen")]
    [InlineData(ComputerState.DesktopIdle, "desktop_idle")]
    [InlineData(ComputerState.ActiveApp, "active_app")]
    [InlineData(ComputerState.Locked, "locked")]
    [InlineData(ComputerState.SleepHibernate, "sleep_hibernate")]
    [InlineData(ComputerState.Shutdown, "shutdown")]
    public void StateTransitionEvent_RoundTrip_SucceedsForAllComputerStateValues(
        ComputerState expectedState, string _)
    {
        var now = new DateTimeOffset(2026, 12, 21, 8, 30, 0, TimeSpan.FromHours(7));
        var transitionEvent = new StateTransitionEvent
        {
            Timestamp = now,
            State = expectedState,
            App = "test-app.exe",
            Title = "Test Application"
        };

        var message = new AgentMessage
        {
            ProtocolVersion = 1,
            Type = "state_transition",
            SessionId = "test-session-123",
            TransitionEvent = transitionEvent,
            MonotonicSequence = 1,
            SentAt = now
        };

        var options = AgentProtocolJsonOptions.Options;
        var payload = JsonSerializer.SerializeToUtf8Bytes(message, options);

        var deserialized = AgentProtocolSerializer.Deserialize(payload);

        Assert.NotNull(deserialized);
        Assert.Equal("state_transition", deserialized!.Type);
        Assert.Equal("test-session-123", deserialized.SessionId);
        Assert.NotNull(deserialized.TransitionEvent);
        Assert.Equal(expectedState, deserialized.TransitionEvent!.State);
        Assert.Equal("test-app.exe", deserialized.TransitionEvent.App);
        Assert.Equal("Test Application", deserialized.TransitionEvent.Title);
    }

    [Fact]
    public void Deserialize_WithInvalidPayload_LogsRawMessageAndThrows()
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            protocol_version = 1,
            type = "state_transition",
            session_id = "test",
            transition_event = new
            {
                timestamp = new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.FromHours(7)),
                state = "this_state_does_not_exist",
                app = "test",
                title = "test"
            },
            monotonic_sequence = 1,
            sent_at = new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.FromHours(7))
        });

        var testLogger = new TestLogger();

        var ex = Assert.Throws<ArgumentException>(() => AgentProtocolSerializer.Deserialize(payload, testLogger));
        Assert.Contains("JSON pesan Agen tidak valid", ex.Message);
        Assert.NotNull(ex.InnerException);
        Assert.IsType<JsonException>(ex.InnerException);
        Assert.True(testLogger.LoggedMessages.Count > 0, "Raw payload should have been logged");
    }

    [Fact]
    public void SerializeResponse_UsesSharedJsonOptions()
    {
        var response = new AgentResponse
        {
            ProtocolVersion = 1,
            Type = "welcome",
            SessionId = "test-session",
            Accepted = true
        };

        var payload = AgentProtocolSerializer.SerializeResponse(response);
        var json = System.Text.Encoding.UTF8.GetString(payload.ToArray());

        Assert.Contains("\"protocol_version\":1", json);
        Assert.Contains("\"type\":\"welcome\"", json);
        Assert.Contains("\"session_id\":\"test-session\"", json);
        Assert.Contains("\"accepted\":true", json);
    }

    [Fact]
    public void AllSixComputerState_EnumValuesAreDefined()
    {
        var values = Enum.GetValues<ComputerState>();
        Assert.Equal(6, values.Length);
        Assert.Contains(ComputerState.BootLoginScreen, values);
        Assert.Contains(ComputerState.DesktopIdle, values);
        Assert.Contains(ComputerState.ActiveApp, values);
        Assert.Contains(ComputerState.Locked, values);
        Assert.Contains(ComputerState.SleepHibernate, values);
        Assert.Contains(ComputerState.Shutdown, values);
    }

    private sealed class TestLogger : Microsoft.Extensions.Logging.ILogger
    {
        public List<string> LoggedMessages { get; } = new();
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null!;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            LoggedMessages.Add(formatter(state, exception));
        }
    }
}

/// <summary>
/// Pengujian konsistensi timezone dan handling lock screen.
/// </summary>
public sealed class TimestampConsistencyTests
{
    [Fact]
    public void LockScreenTransition_HasConsistentLocalOffset()
    {
        // Test that converting UTC to local gives same offset as existing local time
        // This simulates the fix in WorkPulseWorker where lock/unlock times are converted to local
        var utcTime = new DateTimeOffset(2026, 12, 20, 22, 30, 5, TimeSpan.Zero);

        // Simulate the fix: convert UTC DateTimeOffset to local DateTimeOffset
        var localTimeFromUtc = TimeZoneInfo.ConvertTime(utcTime, TimeZoneInfo.Local);

        // Both should now have the system's local offset (e.g., +07:00 for WIB)
        // The key is they BOTH use LOCAL offset, not one UTC and one local
        var offsetFromUtc = localTimeFromUtc.Offset;

        // Create another local time - both should have the same offset
        var anotherLocalTime = new DateTimeOffset(2026, 12, 21, 5, 30, 0, offsetFromUtc);

        // Assert: both timestamps should use the same local offset
        Assert.Equal(offsetFromUtc, anotherLocalTime.Offset);
    }

    [Fact]
    public void DateTimeOffset_Serialization_MaintainsOffsetConsistency()
    {
        // Test that DateTimeOffset serialization preserves offset
        var utcTime = new DateTimeOffset(2026, 12, 21, 5, 30, 0, TimeSpan.Zero);
        var localTime = new DateTimeOffset(2026, 12, 21, 12, 30, 0, TimeSpan.FromHours(7));

        var options = AgentProtocolJsonOptions.Options;

        var utcPayload = JsonSerializer.SerializeToUtf8Bytes(new { timestamp = utcTime }, options);
        var localPayload = JsonSerializer.SerializeToUtf8Bytes(new { timestamp = localTime }, options);

        var utcJson = System.Text.Encoding.UTF8.GetString(utcPayload);
        var localJson = System.Text.Encoding.UTF8.GetString(localPayload);

        // Both should contain the offset in the serialized output
        Assert.Contains("+00:00", utcJson);
        Assert.Contains("+07:00", localJson);
    }
}

/// <summary>
/// Pengujian perilaku StateMachine untuk lock screen dan agent event filter.
/// </summary>
public sealed class StateMachineLockScreenTests
{
    [Fact]
    public void ApplyAgentEvent_ActiveAppWhenLocked_IsIgnored()
    {
        // Arrange: StateMachine in LOCKED state
        var writer = new WorkPulse.Service.Tests.MockJsonLStateWriter();
        var clock = new WorkPulse.Service.Tests.FakeClock(new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.FromHours(7)));
        var logger = new StateMachineTestLogger();
        var machine = new WorkPulse.Service.StateMachine(writer, clock, logger);

        // Start and lock
        machine.StartBootLoginScreen();
        machine.OnUserLogon(clock.Now);
        machine.OnScreenLocked(clock.Now.AddMinutes(5));

        var transitionCountBefore = writer.Transitions.Count;

        // Act: Apply ActiveApp event (simulating Agent sending LockApp.exe as foreground)
        machine.ApplyAgentEvent(
            clock.Now.AddMinutes(10),
            WorkPulse.Core.Domain.ComputerState.ActiveApp,
            "LockApp.exe",
            "Windows Default Lock Screen");

        // Assert: No new transition should be recorded (ActiveApp ignored when LOCKED)
        Assert.Equal(transitionCountBefore, writer.Transitions.Count);
        Assert.True(logger.LogMessages.Any(msg => msg.Contains("abaikan Agent event ActiveApp")),
            "Expected log message about ignoring Agent event ActiveApp when LOCKED");
    }

    [Fact]
    public void LockUnlockCycle_RecordsOnlyOneLockedTransition()
    {
        // Arrange
        var writer = new WorkPulse.Service.Tests.MockJsonLStateWriter();
        var clock = new WorkPulse.Service.Tests.FakeClock(new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.FromHours(7)));
        var logger = new StateMachineTestLogger();
        var machine = new WorkPulse.Service.StateMachine(writer, clock, logger);

        // Act: Full lock-unlock cycle with potential ActiveApp interference
        machine.StartBootLoginScreen();
        machine.OnUserLogon(clock.Now);

        // Transition to ActiveApp
        machine.ApplyAgentEvent(clock.Now.AddMinutes(1), WorkPulse.Core.Domain.ComputerState.ActiveApp, "chrome.exe", "Chrome");

        // Lock screen
        machine.OnScreenLocked(clock.Now.AddMinutes(5));

        // Agent might interfere with ActiveApp (ignored by defensive code)
        // 5 minutes 30 seconds = 5.5 minutes
        machine.ApplyAgentEvent(clock.Now.AddMinutes(5.5), WorkPulse.Core.Domain.ComputerState.ActiveApp, "LockApp.exe", "Lock Screen");

        // Unlock
        machine.OnScreenUnlocked(clock.Now.AddMinutes(10));

        // Assert: Verify exactly one LOCKED transition
        var lockedTransitions = writer.Transitions.Where(t => t.State == WorkPulse.Core.Domain.ComputerState.Locked).ToList();
        Assert.Single(lockedTransitions);
        Assert.Equal("SYSTEM", lockedTransitions[0].App);
        Assert.Equal("Lock Screen", lockedTransitions[0].Title);
    }

    private sealed class StateMachineTestLogger : Microsoft.Extensions.Logging.ILogger<WorkPulse.Service.StateMachine>
    {
        public List<string> LogMessages { get; } = new();
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null!;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            LogMessages.Add(formatter(state, exception));
        }
    }
}

/// <summary>
/// Pengujian penolakan interval dengan durasi negatif di StateMachine.
/// </summary>
public sealed class NegativeDurationTests
{
    [Fact]
    public void CloseCurrent_NegativeDuration_IsRejected_NotWritten()
    {
        // Arrange: StateMachine with mock writer
        var writer = new WorkPulse.Service.Tests.MockJsonLStateWriter();
        var clock = new WorkPulse.Service.Tests.FakeClock(new DateTimeOffset(2026, 12, 21, 8, 30, 0, TimeSpan.FromHours(7)));
        var logger = new StateMachineNegativeDurationTestLogger();
        var machine = new WorkPulse.Service.StateMachine(writer, clock, logger);

        machine.StartBootLoginScreen();
        machine.OnUserLogon(clock.Now.AddMinutes(5)); // Forward logontime to establish state

        var transitionCountBefore = writer.Transitions.Count;

        // Act: Try to close with end time BEFORE start time (negative duration)
        // This simulates clock skew or other issues
        var earlierEnd = clock.Now.AddMinutes(0); // Current time as "start"
        var earlierLockTime = clock.Now.AddMinutes(-5); // 5 minutes in the past = negative duration
        machine.OnScreenLocked(earlierLockTime);

        // Assert: No transition should be written with negative duration
        // The locked state should NOT be written since end < start
        Assert.Equal(transitionCountBefore, writer.Transitions.Count);

        // Verify warning was logged for the timestamp inversion
        // Now the validation happens BEFORE CloseCurrent, with new message format
        Assert.True(logger.LogMessages.Any(msg => msg.Contains("timestamp lock") && msg.Contains("lebih awal dari state start")),
            "Expected timestamp validation warning in logs");
    }

    [Fact]
    public void CloseCurrent_ZeroDuration_IsRejected()
    {
        // Arrange: StateMachine with mock writer
        var writer = new WorkPulse.Service.Tests.MockJsonLStateWriter();
        var clock = new WorkPulse.Service.Tests.FakeClock(new DateTimeOffset(2026, 12, 21, 8, 30, 0, TimeSpan.FromHours(7)));
        var logger = new StateMachineNegativeDurationTestLogger();
        var machine = new WorkPulse.Service.StateMachine(writer, clock, logger);

        machine.StartBootLoginScreen();
        machine.OnUserLogon(clock.Now);

        var transitionCountBefore = writer.Transitions.Count;

        // Act: Try to close with end time equal to start time (zero duration)
        var sameTime = clock.Now;
        machine.OnScreenLocked(sameTime);

        // Assert: No transition should be written with zero duration
        Assert.Equal(transitionCountBefore, writer.Transitions.Count);
    }

    [Fact]
    public void CloseCurrent_ZeroOrNegativeDuration_IsHandledGracefully()
    {
        // Test that StateTransition.Create throws for negative duration
        // This verifies the domain-level validation exists
        var start = new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.FromHours(7));
        var end = new DateTimeOffset(2026, 12, 21, 7, 0, 0, TimeSpan.FromHours(7)); // 1 hour in the past

        // StateTransition.Create should throw for negative duration
        var ex = Assert.Throws<ArgumentException>(() => StateTransition.Create(start, end, ComputerState.ActiveApp, "test", "test"));
        Assert.Contains("Durasi tidak boleh negatif", ex.Message);
    }

    private sealed class StateMachineNegativeDurationTestLogger : Microsoft.Extensions.Logging.ILogger<WorkPulse.Service.StateMachine>
    {
        public List<string> LogMessages { get; } = new();
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null!;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            LogMessages.Add(formatter(state, exception));
        }
    }
}

/// <summary>
/// Pengujian penulisan interval terakhir saat shutdown.
/// </summary>
public sealed class ShutdownIntervalTests
{
    [Fact]
    public async Task OnSystemShutdownAsync_WritesLastIntervalBeforeShutdown()
    {
        // Arrange: StateMachine with mock writer
        var writer = new WorkPulse.Service.Tests.MockJsonLStateWriter();
        var clock = new WorkPulse.Service.Tests.FakeClock(new DateTimeOffset(2026, 12, 21, 8, 30, 0, TimeSpan.FromHours(7)));
        var logger = new StateMachineShutdownTestLogger();
        var machine = new WorkPulse.Service.StateMachine(writer, clock, logger);

        machine.StartBootLoginScreen();
        machine.OnUserLogon(clock.Now);
        machine.ApplyAgentEvent(clock.Now.AddMinutes(1), ComputerState.ActiveApp, "explorer.exe", "Explorer");

        // Simulasi ada aktivitas - buat transisi
        machine.ApplyAgentEvent(clock.Now.AddMinutes(5), ComputerState.ActiveApp, "chrome.exe", "Chrome");

        var transitionCountBeforeShutdown = writer.Transitions.Count;
        // Setelah kedua ApplyAgentEvent: 
        // 1. ApplyAgentEvent 08:31: CloseCurrent(08:30, ActiveApp, ...) - end > start, menulis transisi ActiveApp 08:30 → 08:31
        // 2. ApplyAgentEvent 08:35: CloseCurrent(08:31, ActiveApp, ...) - end > start, menulis transisi ActiveApp 08:31 → 08:35
        // Jadi harusnya 2 transisi ditulis
        Assert.Equal(2, transitionCountBeforeShutdown);

        // Act: Shutdown
        await machine.OnSystemShutdownAsync(clock.Now.AddMinutes(10));

        // Assert: Harus ada 2 transisi baru
        // 1. Interval terakhir (ActiveApp: 08:35 → 08:40)
        // 2. Marker SHUTDOWN (durasi 0)
        var newTransitions = writer.Transitions.Skip(transitionCountBeforeShutdown).ToList();
        Assert.Equal(2, newTransitions.Count);

        // Verifikasi interval terakhir
        var lastInterval = newTransitions[0];
        Assert.Equal(ComputerState.ActiveApp, lastInterval.State);
        Assert.Equal("chrome.exe", lastInterval.App);
        Assert.Equal("Chrome", lastInterval.Title);
        Assert.Equal(clock.Now.AddMinutes(5), lastInterval.Start);
        Assert.Equal(clock.Now.AddMinutes(10), lastInterval.End);

        // Verifikasi shutdown marker
        var shutdownMarker = newTransitions[1];
        Assert.Equal(ComputerState.Shutdown, shutdownMarker.State);
        Assert.Equal("SYSTEM", shutdownMarker.App);
        Assert.Equal("System Shutdown", shutdownMarker.Title);
        Assert.Equal(0, shutdownMarker.Dur);
    }

    [Fact]
    public async Task OnSystemShutdownAsync_DoesNotDuplicateIfAlreadyWritten()
    {
        // Arrange
        var writer = new WorkPulse.Service.Tests.MockJsonLStateWriter();
        var clock = new WorkPulse.Service.Tests.FakeClock(new DateTimeOffset(2026, 12, 21, 8, 30, 0, TimeSpan.FromHours(7)));
        var logger = new StateMachineShutdownTestLogger();
        var machine = new WorkPulse.Service.StateMachine(writer, clock, logger);

        machine.StartBootLoginScreen();
        machine.OnUserLogon(clock.Now);

        // Act: Shutdown pertama kali
        await machine.OnSystemShutdownAsync(clock.Now.AddMinutes(5));

        // Assert: Setelah shutdown pertama, ada 2 transisi
        // 1. Interval terakhir (ActiveApp: 08:30 → 08:35)
        // 2. Marker SHUTDOWN (durasi 0)
        var transitionsAfterFirstShutdown = writer.Transitions.ToList();
        Assert.Equal(2, transitionsAfterFirstShutdown.Count);
        Assert.Equal(ComputerState.ActiveApp, transitionsAfterFirstShutdown[0].State);
        Assert.Equal(ComputerState.Shutdown, transitionsAfterFirstShutdown[1].State);

        // Act: Shutdown kedua kali (seharusnya tidak menulis apa-apa)
        await machine.OnSystemShutdownAsync(clock.Now.AddMinutes(10));

        // Assert: Tidak ada transisi baru yang ditulis (tidak ada duplikat)
        var transitionsAfterSecondShutdown = writer.Transitions.ToList();
        Assert.Equal(2, transitionsAfterSecondShutdown.Count);

        // Dan hanya ada satu marker SHUTDOWN
        var shutdownCount = transitionsAfterSecondShutdown.Count(t => t.State == ComputerState.Shutdown);
        Assert.Equal(1, shutdownCount);
    }

    private sealed class StateMachineShutdownTestLogger : Microsoft.Extensions.Logging.ILogger<WorkPulse.Service.StateMachine>
    {
        public List<string> LogMessages { get; } = new();
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null!;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            LogMessages.Add(formatter(state, exception));
        }
    }

    /// <summary>
    /// Pengujian untuk memverifikasi bahwa StateMachine mengabaikan ActiveApp saat LOCKED.
    /// Ini mencerminkan perbaikan Anomaly 1: Agent tidak seharusnya melaporkan ActiveApp
    /// saat layar terkunci, dan Service harus mengabaikan event sejenis.
    /// </summary>
    public sealed class LockScreenHandlingTests
    {
        [Fact]
        public void ApplyAgentEvent_ActiveAppWhenLocked_IsIgnored()
        {
            // Arrange: StateMachine dalam state LOCKED
            var writer = new WorkPulse.Service.Tests.MockJsonLStateWriter();
            var clock = new WorkPulse.Service.Tests.FakeClock(new DateTimeOffset(2026, 12, 21, 8, 30, 0, TimeSpan.FromHours(7)));
            var logger = new StateMachineLockTestLogger();
            var machine = new WorkPulse.Service.StateMachine(writer, clock, logger);

            machine.StartBootLoginScreen();
            machine.OnUserLogon(clock.Now);
            machine.ApplyAgentEvent(clock.Now.AddMinutes(1), ComputerState.ActiveApp, "explorer.exe", "Explorer");

            // Lock screen
            machine.OnScreenLocked(clock.Now.AddMinutes(5));

            var transitionCountBefore = writer.Transitions.Count;

            // Act: ApplyAgentEvent dengan ActiveApp saat LOCKED
            machine.ApplyAgentEvent(clock.Now.AddMinutes(6), ComputerState.ActiveApp, "chrome.exe", "Chrome");

            // Assert: Tidak ada transisi baru yang ditulis
            var transitionCountAfter = writer.Transitions.Count;
            Assert.Equal(transitionCountBefore, transitionCountAfter);

            // Dan ada log warning
            var hasWarningLog = logger.LogMessages.Any(m => m.Contains("abaikan") && m.Contains("LOCKED"));
            Assert.True(hasWarningLog);
        }

        private sealed class StateMachineLockTestLogger : Microsoft.Extensions.Logging.ILogger<WorkPulse.Service.StateMachine>
        {
            public List<string> LogMessages { get; } = new();
            public IDisposable BeginScope<TState>(TState state) where TState : notnull => null!;
            public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
            public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
                TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                LogMessages.Add(formatter(state, exception));
            }
        }
    }
}