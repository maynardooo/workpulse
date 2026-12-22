using MonitoringKantor.Browser;
using MonitoringKantor.Core.Domain;

namespace MonitoringKantor.Agent;

public sealed class BrowserObservationEnricher(BrowserStateCache cache)
{
    private readonly BrowserStateCache _cache = cache ?? throw new ArgumentNullException(nameof(cache));

    public AgentObservation Enrich(AgentObservation observation)
    {
        ArgumentNullException.ThrowIfNull(observation);
        if (observation.MeetingSource == "zoom-mic-camera") return observation;
        var meet = FindPrimaryMeet();
        if (meet is not null) return WithMeet(observation, meet.Value.Browser, meet.Value.Tab);
        if (observation.IsMeeting) return observation;
        var browser = BrowserForProcess(observation.App);
        var tab = browser is null ? null : _cache.Get(browser.Value)?.ActiveTab;
        return browser is null || tab is null ? observation : observation with
        {
            WindowTitle = null,
            Browser = BrowserName(browser.Value),
            Url = tab.Url,
            Title = tab.Title,
            Application = null,
            Document = null,
            MeetingSource = null,
            MeetingUrl = null
        };
    }

    private (BrowserKind Browser, MeetTabSnapshot Tab)? FindPrimaryMeet()
    {
        var snapshots = _cache.GetAllFresh().OrderBy(x => x.Browser).ThenBy(x => x.Sequence).ToArray();
        foreach (var snapshot in snapshots)
        {
            if (snapshot.ActiveTab is null) continue;
            var activeMeet = snapshot.MeetTabs.Where(x => x.TabId == snapshot.ActiveTab.TabId)
                .OrderBy(x => x.TabId).FirstOrDefault();
            if (activeMeet is not null) return (snapshot.Browser, activeMeet);
        }
        foreach (var snapshot in snapshots)
        {
            var meet = snapshot.MeetTabs.OrderBy(x => x.TabId).FirstOrDefault();
            if (meet is not null) return (snapshot.Browser, meet);
        }
        return null;
    }

    private static AgentObservation WithMeet(AgentObservation observation, BrowserKind browser, MeetTabSnapshot meet) => observation with
    {
        App = ProcessName(browser),
        WindowTitle = null,
        Browser = BrowserName(browser),
        Url = meet.Url,
        Title = null,
        Application = null,
        Document = null,
        MeetingSource = "meet-streaming",
        MeetingUrl = meet.Url
    };

    public static BrowserKind? BrowserForProcess(string process) => process.ToLowerInvariant() switch
    {
        "chrome.exe" => BrowserKind.Chrome,
        "msedge.exe" => BrowserKind.Edge,
        "firefox.exe" => BrowserKind.Firefox,
        _ => null
    };

    public static string BrowserName(BrowserKind browser) => browser switch
    {
        BrowserKind.Chrome => "chrome",
        BrowserKind.Edge => "edge",
        BrowserKind.Firefox => "firefox",
        _ => throw new ArgumentOutOfRangeException(nameof(browser))
    };

    public static string ProcessName(BrowserKind browser) => browser switch
    {
        BrowserKind.Chrome => "chrome.exe",
        BrowserKind.Edge => "msedge.exe",
        BrowserKind.Firefox => "firefox.exe",
        _ => throw new ArgumentOutOfRangeException(nameof(browser))
    };
}
