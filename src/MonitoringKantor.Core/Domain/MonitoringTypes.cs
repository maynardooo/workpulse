namespace MonitoringKantor.Core.Domain;

public enum MachineState { Off, Boot, Active, Idle, Locked, LoggedOut, Sleep }
public enum ActivityType { App, BrowserTab, Document, Meeting }
public enum SessionEventType { Login, Logout, Lock, Unlock }

public sealed record StatePeriod(MachineState Type, DateTimeOffset Start, DateTimeOffset End)
{
    public int DurationSeconds => PeriodDuration.InSeconds(Start, End);
}

public sealed class ActivityPeriod
{
    public required ActivityType Type { get; init; }
    public required DateTimeOffset Start { get; init; }
    public required DateTimeOffset End { get; init; }
    public int DurationSeconds => PeriodDuration.InSeconds(Start, End);
    public required string App { get; init; }
    public string? WindowTitle { get; init; }
    public string? Browser { get; init; }
    public string? Url { get; init; }
    public string? Title { get; init; }
    public string? Application { get; init; }
    public string? Document { get; init; }
    public string? MeetingSource { get; init; }
    public string? MeetingUrl { get; init; }
}

public sealed record SessionEvent(SessionEventType Event, DateTimeOffset Time, string User);

internal static class PeriodDuration
{
    public static int InSeconds(DateTimeOffset start, DateTimeOffset end)
    {
        var seconds = (end - start).TotalSeconds;
        if (seconds < 0 || seconds > int.MaxValue || seconds != Math.Floor(seconds))
            throw new ArgumentException($"Periode harus berdurasi detik bulat non-negatif: {start:O} - {end:O}.");
        return (int)seconds;
    }
}
