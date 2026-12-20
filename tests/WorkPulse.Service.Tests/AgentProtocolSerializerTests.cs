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
        ComputerState expectedState, string expectedJsonStateValue)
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