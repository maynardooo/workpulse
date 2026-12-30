using WorkPulse.Core.Privacy;
using Xunit;

namespace WorkPulse.Core.Tests;

/// <summary>
/// Vektor tes pencocokan pengecualian (Fase 5.1). Vektor yang SAMA dipakai
/// di suite server (<c>ExclusionMatcherTests</c> — cermin
/// <c>WorkPulse.Server.Services.ExclusionMatcher</c>); bila satu vektor
/// berubah di sini, ubah juga di sana.
/// </summary>
public sealed class ExclusionFilterTests
{
    [Fact]
    public void DefaultRules_ContainsSeedList_39Rules()
    {
        Assert.Equal(39, ExclusionFilter.DefaultRules.Count);
        Assert.Contains(ExclusionFilter.DefaultRules, r => r.Kind == "process" && r.Pattern == "WhatsApp.exe");
        Assert.Contains(ExclusionFilter.DefaultRules, r => r.Kind == "process" && r.Pattern == "Telegram.exe");
        Assert.Contains(ExclusionFilter.DefaultRules, r => r.Kind == "process" && r.Pattern == "Signal.exe");
        Assert.Contains(ExclusionFilter.DefaultRules, r => r.Kind == "process" && r.Pattern == "LINE.exe");
        Assert.Contains(ExclusionFilter.DefaultRules, r => r.Kind == "title" && r.Pattern == "BRI");
        Assert.Contains(ExclusionFilter.DefaultRules, r => r.Kind == "title" && r.Pattern == "Bank Mandiri");
        Assert.Contains(ExclusionFilter.DefaultRules, r => r.Kind == "title" && r.Pattern == "Good Doctor");
    }

    [Theory]
    [InlineData("WhatsApp.exe", true)]   // sama persis
    [InlineData("whatsapp.exe", true)]   // case-insensitive
    [InlineData("WHATSAPP.EXE", true)]   // case-insensitive + akhiran .EXE
    [InlineData("WhatsApp", true)]       // tanpa .exe tetap cocok
    [InlineData("Telegram.exe", true)]
    [InlineData("Signal.exe", true)]
    [InlineData("LINE.exe", true)]
    [InlineData("chrome.exe", false)]
    [InlineData("WhatsAppWeb.exe", false)] // bukan nama yang sama persis
    [InlineData("WhatsApp.exe.exe", false)] // hanya satu .exe yang dibuang
    [InlineData("", false)]
    public void ProcessRule_ExactAfterNormalization(string app, bool expected)
    {
        var filter = new ExclusionFilter();
        Assert.Equal(expected, filter.IsExcluded(app, "Judul biasa"));
    }

    [Theory]
    [InlineData("BRI - Internet Banking", true)]  // token BRI + frasa Internet Banking
    [InlineData("BRI", true)]                     // token persis
    [InlineData("My BRI Account", true)]           // token di tengah
    [InlineData("Bridge", false)]                  // "BRI" BUKAN substring — batas kata
    [InlineData("BRImo", true)]                    // cocok lewat aturan BRImo (bukan BRI)
    [InlineData("BRImo - Bank BRI", true)]
    [InlineData("klikbca", true)]                  // case-insensitive
    [InlineData("KlikBCA - Internet Banking", true)]
    [InlineData("Bank Mandiri Livin", true)]       // frasa "Bank Mandiri" + "Livin"
    [InlineData("Livin' by Mandiri", true)]        // apostrof = pemisah kata
    [InlineData("WhatsApp Web", true)]
    [InlineData("Telegram Web - Chrome", true)]
    [InlineData("BPJS Kesehatan", true)]
    [InlineData("bpjs-kesehatan", true)]           // strip = pemisah kata
    [InlineData("DANA", false)]                    // sengaja tidak masuk seed
    [InlineData("Discord", false)]                 // sengaja tidak masuk seed
    [InlineData("Google Chrome", false)]
    [InlineData("", false)]
    public void TitleRule_WordBoundary(string title, bool expected)
    {
        var filter = new ExclusionFilter();
        Assert.Equal(expected, filter.IsExcluded("chrome.exe", title));
    }

    [Fact]
    public void TitleNull_OnlyProcessRulesApply()
    {
        var filter = new ExclusionFilter();
        Assert.True(filter.IsExcluded("WhatsApp.exe", null));
        Assert.False(filter.IsExcluded("chrome.exe", null));
    }

    [Fact]
    public void AppNull_TitleRulesStillApply()
    {
        var filter = new ExclusionFilter();
        Assert.True(filter.IsExcluded(null, "BCA"));
        Assert.False(filter.IsExcluded(null, "Google Chrome"));
    }

    [Fact]
    public void BothNull_NotExcluded()
    {
        var filter = new ExclusionFilter();
        Assert.False(filter.IsExcluded(null, null));
    }

    [Fact]
    public void ParseJson_Valid_RoundTrips()
    {
        const string json = """{"rules":[{"kind":"process","pattern":"WhatsApp.exe"},{"kind":"title","pattern":"BRI"}]}""";
        Assert.True(ExclusionFilter.TryParseJson(json, out var rules));
        Assert.NotNull(rules);
        Assert.Equal(2, rules!.Count);
        Assert.Equal(new ExclusionRule("process", "WhatsApp.exe"), rules[0]);
        Assert.Equal(new ExclusionRule("title", "BRI"), rules[1]);

        var serialized = ExclusionFilter.ToJson(rules);
        Assert.True(ExclusionFilter.TryParseJson(serialized, out var reparsed));
        Assert.Equal(rules, reparsed);
    }

    [Fact]
    public void ParseJson_EmptyRulesArray_IsValidEmptyList()
    {
        Assert.True(ExclusionFilter.TryParseJson("""{"rules":[]}""", out var rules));
        Assert.NotNull(rules);
        Assert.Empty(rules!);

        var filter = new ExclusionFilter(rules!);
        Assert.False(filter.IsExcluded("WhatsApp.exe", "BRI"));
    }

    [Theory]
    [InlineData("bukan json")]
    [InlineData("[{\"kind\":\"process\",\"pattern\":\"WhatsApp.exe\"}]")] // root array, bukan object
    [InlineData("{}")] // tanpa "rules"
    [InlineData("""{"rules":"WhatsApp.exe"}""")] // rules bukan array
    [InlineData("""{"rules":[{"kind":"bogus","pattern":"x"}]}""")] // tak-kosong tapi nol aturan valid
    [InlineData("""{"rules":[{"kind":"title","pattern":"!!!"}]}""")] // pola hilang setelah normalisasi
    public void ParseJson_Invalid_ReturnsFalse(string json)
    {
        Assert.False(ExclusionFilter.TryParseJson(json, out var rules));
        Assert.Null(rules);
    }

    [Fact]
    public void ParseJson_BadEntriesSkipped_OthersKept()
    {
        const string json = """{"rules":[{"kind":"bogus","pattern":"x"},{"kind":"title","pattern":"BRI"},{"kind":"process","pattern":""}]}""";
        Assert.True(ExclusionFilter.TryParseJson(json, out var rules));
        Assert.NotNull(rules);
        Assert.Single(rules!);
        Assert.Equal(new ExclusionRule("title", "BRI"), rules![0]);
    }

    [Fact]
    public void SetRules_ReplacesAtomically()
    {
        var filter = new ExclusionFilter();
        Assert.True(filter.IsExcluded("WhatsApp.exe", "x"));

        filter.SetRules(new[] { new ExclusionRule("title", "Notepad") });
        Assert.False(filter.IsExcluded("WhatsApp.exe", "x"));
        Assert.True(filter.IsExcluded("notepad.exe", "Untitled - Notepad"));
    }

    [Fact]
    public void Constructor_InvalidRulesDropped()
    {
        var filter = new ExclusionFilter(new[]
        {
            new ExclusionRule("bogus", "x"),
            new ExclusionRule("title", ""),
            new ExclusionRule("TITLE", "BRI"),
        });
        Assert.Single(filter.Rules);
        Assert.Equal(new ExclusionRule("title", "BRI"), filter.Rules[0]);
    }
}
