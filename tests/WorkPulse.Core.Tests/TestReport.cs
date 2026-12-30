using WorkPulse.Core.Domain;

namespace WorkPulse.Core.Tests;

public static class TestReport
{
    public static StateTransition Transition(
        DateTimeOffset start, ComputerState state, string app = "test.exe", string title = "Test")
    {
        return StateTransition.Create(start, start.AddSeconds(10), state, app, title);
    }
}