using MonitoringKantor.Core.Domain;
using MonitoringKantor.Core.Storage;
using Xunit;

namespace MonitoringKantor.Core.Tests;

public sealed class DailyReportFactoryTests
{
    [Theory]
    [InlineData(14, 59, false, MachineState.Active)]
    [InlineData(15, 0, false, MachineState.Idle)]
    [InlineData(30, 0, false, MachineState.Idle)]
    [InlineData(30, 0, true, MachineState.Active)]
    public void ResolveState_MenerapkanThresholdDanRapat(int minutes, int seconds, bool meeting, MachineState expected)
    {
        var observation = TestReport.Observation(TestReport.Midnight) with
        {
            IdleFor = TimeSpan.FromMinutes(minutes) + TimeSpan.FromSeconds(seconds),
            MeetingSource = meeting ? "zoom-mic-camera" : null
        };
        Assert.Equal(expected, observation.ResolveState(new MonitoringOptions()));
    }

    [Fact]
    public void Options_MenolakThresholdTidakPositif() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new MonitoringOptions { IdleThresholdMinutes = 0 }.Validate());

    [Fact]
    public void Serializer_MembacaContohResmiJsonV1()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "example-2026-12-18.json");
        var report = DailyReportSerializer.Deserialize(File.ReadAllText(path));
        Assert.Equal("1.0", report.SchemaVersion);
        Assert.Equal(86400, report.StatePeriods.Sum(x => x.DurationSeconds));
        Assert.Equal(28980, report.Summary.ActiveSeconds);
        Assert.Equal(4500, report.Summary.MeetingSeconds);
        Assert.Equal(report.ActivityPeriods.Sum(x => x.DurationSeconds), report.Summary.TotalsByApp.Sum(x => x.Seconds));
    }

    [Fact]
    public void Serializer_MenolakSummaryYangTidakKonsisten()
    {
        var json = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "example-2026-12-18.json"))
            .Replace("\"active_seconds\": 28980", "\"active_seconds\": 1", StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => DailyReportSerializer.Deserialize(json));
    }

    [Fact]
    public void Privacy_MenghapusDetailDanAgregatSebelumOutput()
    {
        var json = DailyReportSerializer.Serialize(TestReport.Create(privacy: true));
        Assert.DoesNotContain("window_title", json, StringComparison.Ordinal);
        Assert.Contains("\"totals_by_url\": []", json, StringComparison.Ordinal);
        Assert.Contains("\"totals_by_document\": []", json, StringComparison.Ordinal);
    }
}
