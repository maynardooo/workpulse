using WorkPulse.Core.Domain;
using Xunit;

namespace WorkPulse.Core.Tests;

public sealed class StateTransitionTests
{
    [Fact]
    public void Create_ValidTransition_HasCorrectDuration()
    {
        var start = new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.FromHours(7));
        var end = start.AddSeconds(120);

        var t = StateTransition.Create(start, end, ComputerState.ActiveApp, "chrome.exe", "Google Chrome");

        Assert.Equal(start, t.Start);
        Assert.Equal(end, t.End);
        Assert.Equal(120, t.Dur);
        Assert.Equal(ComputerState.ActiveApp, t.State);
        Assert.Equal("chrome.exe", t.App);
        Assert.Equal("Google Chrome", t.Title);
    }

    [Fact]
    public void Create_NegativeDuration_Throws()
    {
        var start = new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.FromHours(7));
        var end = start.AddSeconds(-10);

        Assert.Throws<ArgumentException>(() =>
            StateTransition.Create(start, end, ComputerState.ActiveApp, "app", "title"));
    }

    [Fact]
    public void StateTransition_SerializesToSnakeCase()
    {
        var start = new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.FromHours(7));
        var end = start.AddSeconds(60);
        var t = StateTransition.Create(start, end, ComputerState.Locked, "SYSTEM", "Lock Screen");

        var options = new System.Text.Json.JsonSerializerOptions
        {
            PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.SnakeCaseLower,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(System.Text.Json.JsonNamingPolicy.SnakeCaseLower) }
        };
        var json = System.Text.Json.JsonSerializer.Serialize(t, options);
        Assert.Contains("\"start\":\"2026-12-21T08:00:00+07:00\"", json);
        Assert.Contains("\"end\":\"2026-12-21T08:01:00+07:00\"", json);
        Assert.Contains("\"dur\":60", json);
        Assert.Contains("\"state\":\"locked\"", json);
        Assert.Contains("\"app\":\"SYSTEM\"", json);
        Assert.Contains("\"title\":\"Lock Screen\"", json);
    }

    [Fact]
    public void AllSixStates_AreDefined()
    {
        Assert.Equal(6, Enum.GetValues<ComputerState>().Length);
        Assert.Contains(ComputerState.BootLoginScreen, Enum.GetValues<ComputerState>());
        Assert.Contains(ComputerState.DesktopIdle, Enum.GetValues<ComputerState>());
        Assert.Contains(ComputerState.ActiveApp, Enum.GetValues<ComputerState>());
        Assert.Contains(ComputerState.Locked, Enum.GetValues<ComputerState>());
        Assert.Contains(ComputerState.SleepHibernate, Enum.GetValues<ComputerState>());
        Assert.Contains(ComputerState.Shutdown, Enum.GetValues<ComputerState>());
    }
}