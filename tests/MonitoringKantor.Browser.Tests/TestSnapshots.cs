namespace MonitoringKantor.Browser.Tests;

internal static class TestSnapshots
{
    public static readonly DateTimeOffset SentAt = new(2026, 12, 19, 10, 15, 30, TimeSpan.Zero);

    public static BrowserSnapshot Create(BrowserKind browser = BrowserKind.Chrome, long sequence = 1) => new()
    {
        SessionId = "session-01",
        Sequence = sequence,
        Browser = browser,
        SentAt = SentAt,
        ActiveTab = new BrowserTabSnapshot
        {
            TabId = 123,
            WindowId = 456,
            Url = "https://contoh.invalid/dokumen?id=42#bagian-2",
            Title = "Dokumen contoh"
        }
    };

    public static BrowserSnapshot WithMeet(BrowserSnapshot? snapshot = null) => (snapshot ?? Create()) with
    {
        MeetTabs =
        [
            new MeetTabSnapshot
            {
                TabId = 123, Url = "https://meet.google.com/abc-defg-hij",
                AudioSending = true, MeasuredAt = SentAt.AddSeconds(-1)
            }
        ]
    };
}
