using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using WorkPulse.Server.Endpoints;
using WorkPulse.Server.Models;
using WorkPulse.Server.Services;
using Xunit;

namespace WorkPulse.Server.Tests;

/// <summary>
/// Tes pencocok pengecualian sisi server (Fase 5.1). Vektor pencocokan
/// yang SAMA dipakai di suite client (<c>ExclusionFilterTests</c> —
/// cermin <c>WorkPulse.Core.Privacy.ExclusionFilter</c>); bila satu vektor
/// berubah di sini, ubah juga di sana.
/// </summary>
public sealed class ExclusionMatcherTests
{
    private static readonly IReadOnlyList<ExclusionRule> Defaults =
        new ExclusionListProvider(dataRoot: null).DefaultRules;

    [Fact]
    public void DefaultRules_ContainsSeedList_39Rules()
    {
        Assert.Equal(39, Defaults.Count);
        Assert.Contains(Defaults, r => r.Kind == "process" && r.Pattern == "WhatsApp.exe");
        Assert.Contains(Defaults, r => r.Kind == "process" && r.Pattern == "Telegram.exe");
        Assert.Contains(Defaults, r => r.Kind == "process" && r.Pattern == "Signal.exe");
        Assert.Contains(Defaults, r => r.Kind == "process" && r.Pattern == "LINE.exe");
        Assert.Contains(Defaults, r => r.Kind == "title" && r.Pattern == "BRI");
        Assert.Contains(Defaults, r => r.Kind == "title" && r.Pattern == "Bank Mandiri");
        Assert.Contains(Defaults, r => r.Kind == "title" && r.Pattern == "Good Doctor");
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
        Assert.Equal(expected, ExclusionMatcher.IsExcluded(app, "Judul biasa", Defaults));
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
        Assert.Equal(expected, ExclusionMatcher.IsExcluded("chrome.exe", title, Defaults));
    }

    [Fact]
    public void TitleNull_OnlyProcessRulesApply()
    {
        Assert.True(ExclusionMatcher.IsExcluded("WhatsApp.exe", null, Defaults));
        Assert.False(ExclusionMatcher.IsExcluded("chrome.exe", null, Defaults));
    }

    [Fact]
    public void AppNull_TitleRulesStillApply()
    {
        Assert.True(ExclusionMatcher.IsExcluded(null, "BCA", Defaults));
        Assert.False(ExclusionMatcher.IsExcluded(null, "Google Chrome", Defaults));
    }

    [Fact]
    public void BothNull_NotExcluded()
    {
        Assert.False(ExclusionMatcher.IsExcluded(null, null, Defaults));
    }

    [Fact]
    public void ParseJson_Valid_RoundTrips()
    {
        const string json = """{"rules":[{"kind":"process","pattern":"WhatsApp.exe"},{"kind":"title","pattern":"BRI"}]}""";
        Assert.True(ExclusionMatcher.TryParseJson(json, out var rules));
        Assert.NotNull(rules);
        Assert.Equal(2, rules!.Count);
        Assert.Equal(new ExclusionRule("process", "WhatsApp.exe"), rules[0]);
        Assert.Equal(new ExclusionRule("title", "BRI"), rules[1]);

        var serialized = ExclusionMatcher.ToJson(rules);
        Assert.True(ExclusionMatcher.TryParseJson(serialized, out var reparsed));
        Assert.Equal(rules, reparsed);
    }

    [Fact]
    public void ParseJson_EmptyRulesArray_IsValidEmptyList()
    {
        Assert.True(ExclusionMatcher.TryParseJson("""{"rules":[]}""", out var rules));
        Assert.NotNull(rules);
        Assert.Empty(rules!);
        Assert.False(ExclusionMatcher.IsExcluded("WhatsApp.exe", "BRI", rules!));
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
        Assert.False(ExclusionMatcher.TryParseJson(json, out var rules));
        Assert.Null(rules);
    }

    [Fact]
    public void ParseJson_BadEntriesSkipped_OthersKept()
    {
        const string json = """{"rules":[{"kind":"bogus","pattern":"x"},{"kind":"title","pattern":"BRI"},{"kind":"process","pattern":""}]}""";
        Assert.True(ExclusionMatcher.TryParseJson(json, out var rules));
        Assert.NotNull(rules);
        Assert.Single(rules!);
        Assert.Equal(new ExclusionRule("title", "BRI"), rules![0]);
    }
}

/// <summary>
/// Tes loader daftar pengecualian: default saat file absen, override saat
/// file ada (termasuk dibaca ulang tanpa restart), korup → default +
/// WP-PRV-001 sekali.
/// </summary>
public sealed class ExclusionProviderTests
{
    private sealed class CapturingLogger : ILogger<ExclusionListProvider>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = new();
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null!;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Entries.Add((logLevel, formatter(state, exception)));
        }
    }

    private static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"wp-excl-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void NoOverrideFile_UsesEmbeddedDefault()
    {
        var dir = NewTempDir();
        try
        {
            var provider = new ExclusionListProvider(dir);
            var rules = provider.GetRules();
            Assert.Equal(39, rules.Count);
            Assert.Contains(rules, r => r.Kind == "process" && r.Pattern == "WhatsApp.exe");
            Assert.Contains(rules, r => r.Kind == "title" && r.Pattern == "BRI");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void NullDataRoot_UsesEmbeddedDefault()
    {
        var provider = new ExclusionListProvider(dataRoot: null);
        Assert.Equal(39, provider.GetRules().Count);
    }

    [Fact]
    public void OverrideFile_PickedUp_AndReloadedWithoutRestart()
    {
        var dir = NewTempDir();
        try
        {
            var path = Path.Combine(dir, "exclusions.json");
            File.WriteAllText(path, """{"rules":[{"kind":"process","pattern":"notepad.exe"}]}""");
            var provider = new ExclusionListProvider(dir);

            var first = provider.GetRules();
            Assert.Single(first);
            Assert.Equal(new ExclusionRule("process", "notepad.exe"), first[0]);

            // Edit file (mtime diubah eksplisit supaya cache tahu) — tanpa
            // restart provider, daftar baru harus berlaku.
            File.WriteAllText(path, """{"rules":[{"kind":"title","pattern":"Bank Rahasia"}]}""");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(2));

            var second = provider.GetRules();
            Assert.Single(second);
            Assert.Equal(new ExclusionRule("title", "Bank Rahasia"), second[0]);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void CorruptOverride_FallsBackToDefault_LogsPrv001Once()
    {
        var dir = NewTempDir();
        try
        {
            var path = Path.Combine(dir, "exclusions.json");
            File.WriteAllText(path, """{"rules": "bukan array"}""");
            var logger = new CapturingLogger();
            var provider = new ExclusionListProvider(dir, logger);

            Assert.Equal(39, provider.GetRules().Count);
            Assert.Equal(39, provider.GetRules().Count);
            Assert.Equal(39, provider.GetRules().Count);

            // WP-PRV-001: error sekali untuk file ini, selanjutnya Debug.
            Assert.Single(logger.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("WP-PRV-001"));
            Assert.DoesNotContain(logger.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("WhatsApp"));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void OverrideDeleted_ReturnsToDefault()
    {
        var dir = NewTempDir();
        try
        {
            var path = Path.Combine(dir, "exclusions.json");
            File.WriteAllText(path, """{"rules":[{"kind":"process","pattern":"notepad.exe"}]}""");
            var provider = new ExclusionListProvider(dir);
            Assert.Single(provider.GetRules());

            File.Delete(path);
            Assert.Equal(39, provider.GetRules().Count);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}

/// <summary>
/// Tes endpoint HTTP: GetConfig selalu membawa `exclusions`, ingest
/// membuang baris yang cocok (+ menghitung `excluded`), POST /live
/// menggosok app/title yang cocok. Tiap tes memakai fixture sendiri
/// (server nyata di 127.0.0.1:0) supaya file exclusions.json yang ditulis
/// satu tes tidak bocor ke tes lain.
/// </summary>
public sealed class ExclusionEndpointTests
{
    private static async Task<TestFixture> NewFixtureAsync()
    {
        var fixture = new TestFixture();
        await fixture.InitializeAsync();
        return fixture;
    }

    private static async Task<JsonElement> GetConfigAsync(TestFixture fixture)
    {
        var response = await fixture.HttpClient.GetAsync($"/clients/{fixture.TestClientId}/config");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.Clone();
    }

    private static string MakeEnvelope(List<ActivityLine> lines)
    {
        var envelope = new { protocol_version = 1, lines };
        return JsonSerializer.Serialize(envelope, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) }
        });
    }

    private static ActivityLine MakeLine(string start, string end, int dur, string app, string title)
    {
        return new ActivityLine
        {
            Start = DateTimeOffset.Parse(start),
            End = DateTimeOffset.Parse(end),
            Dur = dur,
            State = ComputerState.ActiveApp,
            App = app,
            Title = title
        };
    }

    private sealed class IngestResponseDto
    {
        public int Accepted { get; set; }
        public int Duplicates { get; set; }
        public int Rejected { get; set; }
        public int Excluded { get; set; }
    }

    [Fact]
    public async Task GetConfig_IncludesDefaultExclusions()
    {
        var fixture = await NewFixtureAsync();
        try
        {
            var config = await GetConfigAsync(fixture);
            Assert.True(config.TryGetProperty("exclusions", out var exclusions));
            Assert.Equal(JsonValueKind.Array, exclusions.ValueKind);
            Assert.Equal(39, exclusions.GetArrayLength());

            var patterns = exclusions.EnumerateArray()
                .Select(e => e.GetProperty("pattern").GetString())
                .ToHashSet();
            Assert.Contains("WhatsApp.exe", patterns);
            Assert.Contains("BRI", patterns);
            Assert.Contains("Good Doctor", patterns);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task GetConfig_CustomOverride_PickedUpWithoutRestart()
    {
        var fixture = await NewFixtureAsync();
        try
        {
            File.WriteAllText(
                Path.Combine(fixture.DataRoot, "exclusions.json"),
                """{"rules":[{"kind":"process","pattern":"notepad.exe"}]}""");

            var config = await GetConfigAsync(fixture);
            var exclusions = config.GetProperty("exclusions");
            Assert.Equal(1, exclusions.GetArrayLength());
            Assert.Equal("process", exclusions[0].GetProperty("kind").GetString());
            Assert.Equal("notepad.exe", exclusions[0].GetProperty("pattern").GetString());
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task GetConfig_CorruptOverride_FallsBackToDefault()
    {
        var fixture = await NewFixtureAsync();
        try
        {
            File.WriteAllText(
                Path.Combine(fixture.DataRoot, "exclusions.json"),
                """{"rules": "bukan array"}""");

            var config = await GetConfigAsync(fixture);
            Assert.Equal(39, config.GetProperty("exclusions").GetArrayLength());
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task Ingest_ExcludedLines_DroppedAndCounted()
    {
        var fixture = await NewFixtureAsync();
        try
        {
            File.WriteAllText(
                Path.Combine(fixture.DataRoot, "exclusions.json"),
                """{"rules":[{"kind":"process","pattern":"notepad.exe"},{"kind":"title","pattern":"BRI"}]}""");

            const string date = "2026-12-27";
            var lines = new List<ActivityLine>
            {
                MakeLine("2026-12-27T08:00:00.0000000+07:00", "2026-12-27T08:00:10.0000000+07:00", 10, "chrome.exe", "Google Chrome"),
                MakeLine("2026-12-27T08:00:10.0000000+07:00", "2026-12-27T08:00:20.0000000+07:00", 10, "notepad.exe", "Untitled - Notepad"),
                MakeLine("2026-12-27T08:00:20.0000000+07:00", "2026-12-27T08:00:30.0000000+07:00", 10, "chrome.exe", "BRI - Internet Banking"),
            };
            var response = await fixture.HttpClient.PostAsync(
                $"/ingest/{fixture.TestClientId}/activity/{date}",
                new StringContent(MakeEnvelope(lines), Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

            var dto = JsonSerializer.Deserialize<IngestResponseDto>(
                await response.Content.ReadAsStringAsync(),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
            Assert.Equal(1, dto.Accepted);
            Assert.Equal(2, dto.Excluded);
            Assert.Equal(0, dto.Rejected);
            Assert.Equal(0, dto.Duplicates);

            // Hanya baris chrome biasa yang masuk JSONL; tidak ada jejak
            // notepad.exe maupun judul bank di penyimpanan.
            var jsonlPath = Path.Combine(fixture.DataRoot, fixture.TestClientId, $"activity_{date}.jsonl");
            var jsonl = File.ReadAllText(jsonlPath);
            Assert.Single(jsonl.Split('\n', StringSplitOptions.RemoveEmptyEntries));
            Assert.Contains("chrome.exe", jsonl);
            Assert.DoesNotContain("notepad.exe", jsonl);
            Assert.DoesNotContain("BRI", jsonl);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task Live_ExcludedApp_Scrubbed_BeforeStore()
    {
        var fixture = await NewFixtureAsync();
        try
        {
            File.WriteAllText(
                Path.Combine(fixture.DataRoot, "exclusions.json"),
                """{"rules":[{"kind":"process","pattern":"WhatsApp.exe"}]}""");

            var body = """{"state":2,"app":"WhatsApp.exe","title":"WhatsApp","since":"2026-12-27T08:00:00+07:00"}""";
            var post = await fixture.HttpClient.PostAsync(
                $"/live/{fixture.TestClientId}",
                new StringContent(body, Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, post.StatusCode);

            var get = await fixture.HttpClient.GetAsync($"/clients/{fixture.TestClientId}/live");
            Assert.Equal(HttpStatusCode.OK, get.StatusCode);
            using var doc = JsonDocument.Parse(await get.Content.ReadAsStringAsync());
            Assert.Equal("", doc.RootElement.GetProperty("app").GetString());
            Assert.Equal("", doc.RootElement.GetProperty("title").GetString());
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task Live_NonExcludedApp_Preserved()
    {
        var fixture = await NewFixtureAsync();
        try
        {
            var body = """{"state":2,"app":"chrome.exe","title":"Google Chrome","since":"2026-12-27T08:00:00+07:00"}""";
            var post = await fixture.HttpClient.PostAsync(
                $"/live/{fixture.TestClientId}",
                new StringContent(body, Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, post.StatusCode);

            var get = await fixture.HttpClient.GetAsync($"/clients/{fixture.TestClientId}/live");
            using var doc = JsonDocument.Parse(await get.Content.ReadAsStringAsync());
            Assert.Equal("chrome.exe", doc.RootElement.GetProperty("app").GetString());
            Assert.Equal("Google Chrome", doc.RootElement.GetProperty("title").GetString());
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }
}
