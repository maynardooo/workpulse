using MonitoringKantor.Browser;
using MonitoringKantor.Core.Domain;
using Xunit;

namespace MonitoringKantor.Agent.Tests;

public sealed class BrowserObservationEnricherTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 10, 0, 0, TimeSpan.FromHours(7));

    [Fact]
    public void ForegroundCocok_MenjadiBrowserTabDenganUrlLengkap()
    {
        var cache = new BrowserStateCache();
        cache.Apply(Snapshot(BrowserKind.Chrome));
        var original = Observation("chrome.exe");
        var result = new BrowserObservationEnricher(cache).Enrich(original);
        Assert.Equal("chrome", result.Browser);
        Assert.Equal("https://contoh.invalid/a?x=1#frag", result.Url);
        Assert.Equal("Tab contoh", result.Title);
        Assert.Null(result.WindowTitle);
        Assert.Equal(original.Timestamp, result.Timestamp);
        Assert.Equal(ActivityType.BrowserTab, result.ActivityType);
    }

    [Fact]
    public void ForegroundTidakCocok_TidakMemakaiUrlBrowserLain()
    {
        var cache = new BrowserStateCache();
        cache.Apply(Snapshot(BrowserKind.Chrome));
        var result = new BrowserObservationEnricher(cache).Enrich(Observation("firefox.exe"));
        Assert.Equal("firefox.exe", result.App);
        Assert.Null(result.Url);
        Assert.Equal(ActivityType.App, result.ActivityType);
    }

    [Fact]
    public void Meet_MenimpaSinyalCapabilityDanMenjadiPengecualianIdle()
    {
        var cache = new BrowserStateCache();
        cache.Apply(Snapshot(BrowserKind.Edge, meet: true));
        var original = Observation("WINWORD.EXE") with { MeetingSource = "capability-access-manager" };
        var result = new BrowserObservationEnricher(cache).Enrich(original);
        Assert.Equal("msedge.exe", result.App);
        Assert.Equal("edge", result.Browser);
        Assert.Equal("meet-streaming", result.MeetingSource);
        Assert.Equal("https://meet.google.com/abc-defg-hij", result.MeetingUrl);
        Assert.Equal(MachineState.Active, result.ResolveState(new MonitoringOptions { IdleThresholdMinutes = 15 }));
    }

    [Fact]
    public void Zoom_MempunyaiPrioritasDiAtasMeet()
    {
        var cache = new BrowserStateCache();
        cache.Apply(Snapshot(BrowserKind.Chrome, meet: true));
        var result = new BrowserObservationEnricher(cache).Enrich(
            Observation("Zoom.exe") with { MeetingSource = "zoom-mic-camera" });
        Assert.Equal("Zoom.exe", result.App);
        Assert.Equal("zoom-mic-camera", result.MeetingSource);
        Assert.Null(result.MeetingUrl);
    }

    [Fact]
    public void Sanitize_SetelahEnrichment_MenghapusDataPrivat()
    {
        var cache = new BrowserStateCache();
        cache.Apply(Snapshot(BrowserKind.Firefox, meet: true));
        var result = new BrowserObservationEnricher(cache).Enrich(Observation("firefox.exe")).Sanitize(true);
        Assert.Null(result.Url);
        Assert.Null(result.Title);
        Assert.Null(result.MeetingUrl);
        Assert.Equal("firefox", result.Browser);
        Assert.Equal("meet-streaming", result.MeetingSource);
    }

    private static AgentObservation Observation(string app) => new()
    {
        Timestamp = Now,
        App = app,
        IdleFor = TimeSpan.FromMinutes(30),
        WindowTitle = "Judul Win32"
    };

    private static BrowserSnapshot Snapshot(BrowserKind browser, bool meet = false) => new()
    {
        SessionId = $"session-{browser}",
        Sequence = 1,
        Browser = browser,
        SentAt = Now,
        ActiveTab = new BrowserTabSnapshot
        {
            TabId = 1,
            WindowId = 2,
            Url = "https://contoh.invalid/a?x=1#frag",
            Title = "Tab contoh"
        },
        MeetTabs = meet
            ? [new MeetTabSnapshot { TabId = 1, Url = "https://meet.google.com/abc-defg-hij", AudioSending = true, MeasuredAt = Now }]
            : []
    };
}
