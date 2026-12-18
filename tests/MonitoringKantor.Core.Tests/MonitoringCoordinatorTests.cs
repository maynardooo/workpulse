using MonitoringKantor.Core.Collection;
using MonitoringKantor.Core.Domain;
using MonitoringKantor.Core.Storage;
using Xunit;

namespace MonitoringKantor.Core.Tests;

public sealed class MonitoringCoordinatorTests
{
    [Fact]
    public async Task Rollover_MemotongAktivitasTepatPadaMidnight()
    {
        var store = new MemoryStore();
        var coordinator = new MonitoringCoordinator(TestReport.Context, new MonitoringOptions(), store);
        await coordinator.ProcessAsync(TestReport.Observation(TestReport.Midnight.AddSeconds(-10)));
        await coordinator.ProcessAsync(TestReport.Observation(TestReport.Midnight.AddSeconds(10)));

        var report = Assert.Single(store.Reports);
        Assert.Equal(86400, report.StatePeriods.Sum(x => x.DurationSeconds));
        var activity = Assert.Single(report.ActivityPeriods);
        Assert.Equal(TestReport.Midnight.AddSeconds(-10), activity.Start);
        Assert.Equal(TestReport.Midnight, activity.End);
        Assert.Equal(10, activity.DurationSeconds);
        Assert.Equal(10, coordinator.CreateSnapshot(TestReport.Midnight.AddSeconds(10)).ActivityPeriods.Single().DurationSeconds);
    }

    [Fact]
    public async Task Rollover_MeetingDanBeberapaHari_TetapKonsisten()
    {
        var store = new MemoryStore();
        var coordinator = new MonitoringCoordinator(TestReport.Context, new MonitoringOptions(), store);
        var start = TestReport.Midnight.AddSeconds(-1);
        var observation = TestReport.Observation(start, "Zoom.exe") with
        { Url = null, Browser = null, Title = null, MeetingSource = "zoom-mic-camera", IdleFor = TimeSpan.FromHours(2) };
        await coordinator.ProcessAsync(observation);
        await coordinator.ProcessAsync(observation with { Timestamp = TestReport.Midnight.AddDays(2).AddSeconds(1) });

        Assert.Equal(3, store.Reports.Count);
        Assert.All(store.Reports, x => Assert.Equal(86400, x.StatePeriods.Sum(p => p.DurationSeconds)));
        Assert.All(store.Reports, x => Assert.Equal(x.Summary.ActiveSeconds, x.Summary.MeetingSeconds));
        Assert.Equal(new[] { 1, 86400, 86400 }, store.Reports.Select(x => x.ActivityPeriods.Single().DurationSeconds).ToArray());
    }

    [Fact]
    public async Task ObservasiSama_TidakMembuatPeriodeNol()
    {
        var store = new MemoryStore();
        var coordinator = new MonitoringCoordinator(TestReport.Context, new MonitoringOptions(), store);
        var time = TestReport.Midnight.AddSeconds(-20);
        await coordinator.ProcessAsync(TestReport.Observation(time));
        await coordinator.ProcessAsync(TestReport.Observation(time));
        await coordinator.ProcessAsync(TestReport.Observation(time.AddSeconds(21)));
        Assert.Single(store.Reports.Single().ActivityPeriods);
    }

    [Fact]
    public async Task TimestampMundur_DitolakDenganKonteks()
    {
        var coordinator = new MonitoringCoordinator(TestReport.Context, new MonitoringOptions(), new MemoryStore());
        await coordinator.ProcessAsync(TestReport.Observation(TestReport.Midnight.AddSeconds(-1)));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            coordinator.ProcessAsync(TestReport.Observation(TestReport.Midnight.AddSeconds(-2))));
        Assert.Contains("Timestamp mundur", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ObservasiTepatMidnight_MasukHariBaru()
    {
        var store = new MemoryStore();
        var coordinator = new MonitoringCoordinator(TestReport.Context, new MonitoringOptions(), store);
        await coordinator.ProcessAsync(TestReport.Observation(TestReport.Midnight.AddSeconds(-1)));
        await coordinator.ProcessAsync(TestReport.Observation(TestReport.Midnight, "EXCEL.EXE") with
        { Url = null, Browser = null, Application = "Microsoft Excel", Document = "Anggaran.xlsx" });
        var report = Assert.Single(store.Reports);
        Assert.Equal(TestReport.Midnight, report.StatePeriods[^1].End);
        Assert.Equal(TestReport.Midnight, report.ActivityPeriods.Single().End);
        var snapshot = coordinator.CreateSnapshot(TestReport.Midnight.AddSeconds(5));
        Assert.Equal("EXCEL.EXE", snapshot.ActivityPeriods.Single().App);
        Assert.Equal(5, snapshot.ActivityPeriods.Single().DurationSeconds);
    }

    [Fact]
    public async Task PrivacyPadaCoordinator_MenghapusUrlJudulDanDokumen()
    {
        var store = new MemoryStore();
        var coordinator = new MonitoringCoordinator(TestReport.Context with { PrivacyMode = true }, new MonitoringOptions(), store);
        var observation = TestReport.Observation(TestReport.Midnight.AddSeconds(-1), "WINWORD.EXE") with
        { WindowTitle = "Laporan - Word", Application = "Microsoft Word", Document = "Laporan.docx" };
        await coordinator.ProcessAsync(observation);
        await coordinator.ProcessAsync(observation with { Timestamp = TestReport.Midnight.AddSeconds(1) });
        var json = DailyReportSerializer.Serialize(store.Reports.Single());
        Assert.DoesNotContain("Laporan", json, StringComparison.Ordinal);
        Assert.DoesNotContain("https://", json, StringComparison.Ordinal);
        Assert.Empty(store.Reports.Single().Summary.TotalsByUrl);
        Assert.Empty(store.Reports.Single().Summary.TotalsByDocument);
    }

    private sealed class MemoryStore : IDailyReportStore
    {
        public List<DailyActivityReport> Reports { get; } = [];
        public Task WriteAsync(DailyActivityReport report, CancellationToken cancellationToken)
        { Reports.Add(report); return Task.CompletedTask; }
    }
}
