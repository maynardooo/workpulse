using MonitoringKantor.Core.Domain;

namespace MonitoringKantor.Core.Tests;

internal static class TestReport
{
    public static readonly DateTimeOffset Midnight = new(2026, 12, 19, 0, 0, 0, TimeSpan.FromHours(7));
    public static readonly DailyReportContext Context = new("PC-UJI", "budi.santoso", false, null);

    public static DailyActivityReport Create(bool privacy = false)
    {
        var start = Midnight.AddDays(-1);
        var activity = new ActivityPeriod
        {
            Type = ActivityType.App,
            Start = start,
            End = Midnight,
            App = "WINWORD.EXE",
            WindowTitle = privacy ? null : "Laporan - Word"
        };
        return DailyReportFactory.Create(DateOnly.FromDateTime(start.DateTime), Midnight,
            Context with { PrivacyMode = privacy }, new MonitoringOptions(), [], [new StatePeriod(MachineState.Active, start, Midnight)], [activity]);
    }

    public static AgentObservation Observation(DateTimeOffset timestamp, string app = "chrome.exe") => new()
    {
        Timestamp = timestamp,
        App = app,
        IdleFor = TimeSpan.Zero,
        Url = "https://example.com/",
        Browser = "chrome",
        Title = "Example"
    };
}
