using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using WorkPulse.Server.Endpoints;
using WorkPulse.Server.Models;
using WorkPulse.Server.Storage;
using Xunit;

namespace WorkPulse.Server.Tests;

/// <summary>
/// Tes aturan produktivitas + inventaris (Fase 1, arah baru 25 Des 2026:
/// aturan di SQLite, bukan rules.json).
/// CATATAN KOORDINASI: endpoint ini diuji langsung pada class RulesEndpoints
/// (dan SqliteStorage), BUKAN lewat HTTP TestFixture — Program.cs belum
/// me-wire route /rules, /inventory, dan middleware login (koordinator yang
/// melakukannya; lihat snippet registrasi di laporan). Begitu di-wire,
/// hapus Skip pada Auth_Returns401_WithoutLogin dan tambahkan tes HTTP
/// GET/POST /rules memakai _fixture.HttpClient seperti ReadTests.
/// </summary>
public class RulesTests : IClassFixture<TestFixture>
{
    private readonly TestFixture _fixture;

    public RulesTests(TestFixture fixture)
    {
        _fixture = fixture;
    }

    private static async Task<(int StatusCode, string Body)> ExecuteAsync(IResult result)
    {
        var context = new DefaultHttpContext();
        // TypedResults (Results.Ok/BadRequest/NotFound) membaca ILoggerFactory
        // dan IOptions<JsonOptions> dari RequestServices — tanpa keduanya
        // ExecuteAsync melempar InvalidOperationException.
        context.RequestServices = new ServiceCollection()
            .AddLogging()
            .Configure<JsonOptions>(_ => { })
            .BuildServiceProvider();
        context.Response.Body = new MemoryStream();
        await result.ExecuteAsync(context);
        context.Response.Body.Seek(0, SeekOrigin.Begin);
        var body = await new StreamReader(context.Response.Body).ReadToEndAsync();
        return (context.Response.StatusCode, body);
    }

    private static async Task<(int StatusCode, string Body)> PostAsync(RulesEndpoints endpoints, string json)
    {
        var context = new DefaultHttpContext();
        var bytes = Encoding.UTF8.GetBytes(json);
        context.Request.Body = new MemoryStream(bytes);
        context.Request.ContentType = "application/json";
        context.Request.ContentLength = bytes.Length;
        var result = await endpoints.PostRules(context.Request);
        return await ExecuteAsync(result);
    }

    private static SqliteStorage FreshStorage()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"workpulse-rules-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return new SqliteStorage(Path.Combine(dir, "workpulse.db"));
    }

    [Fact]
    public async Task SeedDefaults_RulesContain_Desain32_AndSipdTitle()
    {
        using var storage = FreshStorage();
        var endpoints = new RulesEndpoints(storage);

        var (status, body) = await ExecuteAsync(endpoints.GetRules());

        Assert.Equal(200, status);
        using var doc = JsonDocument.Parse(body);
        Assert.Equal("v1", doc.RootElement.GetProperty("version").GetString());
        Assert.Equal("2026-12-25", doc.RootElement.GetProperty("effectiveDate").GetString());
        Assert.Equal(480, doc.RootElement.GetProperty("workHours").GetProperty("workMinutesPerDay").GetInt32());
        Assert.Equal("08:00", doc.RootElement.GetProperty("workHours").GetProperty("start").GetString());
        Assert.Equal("17:00", doc.RootElement.GetProperty("workHours").GetProperty("end").GetString());
        Assert.True(doc.RootElement.GetProperty("meetingCountsAsWork").GetBoolean());
        Assert.False(doc.RootElement.GetProperty("mediaCountsAsWork").GetBoolean());
        // Whitelist pelatihan kosong di v1.
        Assert.Equal(0, doc.RootElement.GetProperty("trainingWhitelist").GetProperty("urls").GetArrayLength());
        // Aturan exe DESAIN 3.2.
        Assert.Contains("\"app\":\"winword.exe\"", body);
        Assert.Contains("\"app\":\"excel.exe\"", body);
        Assert.Contains("\"app\":\"explorer.exe\"", body);
        // Aturan judul SIPD (fallback) harus ada.
        Assert.Contains("sistem informasi pemerintahan daerah", body);
        Assert.Contains("\"contains\":\"youtube\"", body);
        // Seed hanya sekali: panggilan kedua tidak menduplikasi.
        var (_, body2) = await ExecuteAsync(endpoints.GetRules());
        Assert.Equal(body, body2);
    }

    [Fact]
    public async Task PostRules_Upsert_ThenGet_ShowsNewRule()
    {
        using var storage = FreshStorage();
        var endpoints = new RulesEndpoints(storage);

        var (status, body) = await PostAsync(endpoints,
            "{\"action\":\"upsert\",\"kind\":\"app\",\"pattern\":\"NOTEPAD.EXE\",\"category\":\"netral\"}");

        Assert.Equal(200, status);
        // Pola dinormalisasi ke huruf kecil.
        Assert.Contains("\"app\":\"notepad.exe\"", body);
        var (status2, body2) = await ExecuteAsync(endpoints.GetRules());
        Assert.Equal(200, status2);
        Assert.Contains("\"app\":\"notepad.exe\"", body2);
    }

    [Fact]
    public async Task PostRules_Upsert_InvalidCategory_Returns400()
    {
        using var storage = FreshStorage();
        var endpoints = new RulesEndpoints(storage);

        var (status, body) = await PostAsync(endpoints,
            "{\"action\":\"upsert\",\"kind\":\"app\",\"pattern\":\"game.exe\",\"category\":\"belum-dikategorikan\"}");

        Assert.Equal(400, status);
        Assert.Contains("tidak dikenal", body);
    }

    [Fact]
    public async Task PostRules_Upsert_InvalidKind_Returns400()
    {
        using var storage = FreshStorage();
        var endpoints = new RulesEndpoints(storage);

        var (status, _) = await PostAsync(endpoints,
            "{\"action\":\"upsert\",\"kind\":\"registry\",\"pattern\":\"x\",\"category\":\"kerja\"}");

        Assert.Equal(400, status);
    }

    [Fact]
    public async Task PostRules_Delete_RemovesRule_AndMissing_Returns404()
    {
        using var storage = FreshStorage();
        var endpoints = new RulesEndpoints(storage);

        var (status, _) = await PostAsync(endpoints,
            "{\"action\":\"delete\",\"kind\":\"app\",\"pattern\":\"WINWORD.EXE\"}");
        Assert.Equal(200, status);
        var (_, body) = await ExecuteAsync(endpoints.GetRules());
        Assert.DoesNotContain("\"app\":\"winword.exe\"", body);

        var (status404, _) = await PostAsync(endpoints,
            "{\"action\":\"delete\",\"kind\":\"app\",\"pattern\":\"tidak-ada.exe\"}");
        Assert.Equal(404, status404);
    }

    [Fact]
    public async Task PostRules_Replace_ReplacesAllRules()
    {
        using var storage = FreshStorage();
        var endpoints = new RulesEndpoints(storage);

        var (status, body) = await PostAsync(endpoints,
            "{\"action\":\"replace\",\"rules\":{" +
            "\"version\":\"v1\",\"effectiveDate\":\"2026-12-25\"," +
            "\"workHours\":{\"start\":\"09:00\",\"end\":\"18:00\",\"breakStart\":\"12:00\",\"breakEnd\":\"13:00\",\"workMinutesPerDay\":480}," +
            "\"appRules\":[{\"app\":\"custom.exe\",\"category\":\"kerja\"}]," +
            "\"domainRules\":[],\"titleRules\":[]}}");

        Assert.Equal(200, status);
        Assert.Contains("\"app\":\"custom.exe\"", body);
        Assert.DoesNotContain("\"app\":\"winword.exe\"", body);
        Assert.Equal("09:00", JsonDocument.Parse(body).RootElement.GetProperty("workHours").GetProperty("start").GetString());
    }

    [Fact]
    public async Task PostRules_InvalidJson_Returns400()
    {
        using var storage = FreshStorage();
        var endpoints = new RulesEndpoints(storage);

        var (status, _) = await PostAsync(endpoints, "{ bukan json");

        Assert.Equal(400, status);
    }

    [Fact]
    public async Task Inventory_DistinctApps_FromIngestedLines()
    {
        var date = "2026-12-25";
        var lines = new List<ActivityLine>
        {
            new() { Start = DateTimeOffset.Parse("2026-12-25T01:42:33.0000000+07:00"), End = DateTimeOffset.Parse("2026-12-25T01:42:40.0000000+07:00"), Dur = 7, State = ComputerState.ActiveApp, App = "chrome.exe", Title = "RAINBOW RUBY RTV … — YouTube" },
            new() { Start = DateTimeOffset.Parse("2026-12-25T01:42:46.0000000+07:00"), End = DateTimeOffset.Parse("2026-12-25T01:47:28.0000000+07:00"), Dur = 282, State = ComputerState.ActiveApp, App = "explorer.exe", Title = "Program Manager" },
            new() { Start = DateTimeOffset.Parse("2026-12-25T09:00:00.0000000+07:00"), End = DateTimeOffset.Parse("2026-12-25T09:05:00.0000000+07:00"), Dur = 300, State = ComputerState.ActiveApp, App = "WINWORD.EXE", Title = "Surat Dinas - Word" },
            new() { Start = DateTimeOffset.Parse("2026-12-25T09:05:00.0000000+07:00"), End = DateTimeOffset.Parse("2026-12-25T09:06:00.0000000+07:00"), Dur = 60, State = ComputerState.ActiveApp, App = "chrome.exe", Title = "Sistem Informasi Pemerintahan Daerah - Penatausahaan" },
        };
        var envelope = new { protocol_version = 1, lines };
        var body = JsonSerializer.Serialize(envelope, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) }
        });
        var ingestResp = await _fixture.HttpClient.PostAsync($"/ingest/{_fixture.TestClientId}/activity/{date}",
            new StringContent(body, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, ingestResp.StatusCode);

        var endpoints = new RulesEndpoints(_fixture.SqliteStorage);
        var (status, json) = await ExecuteAsync(endpoints.GetInventory());

        Assert.Equal(200, status);
        using var doc = JsonDocument.Parse(json);
        var all = doc.RootElement.GetProperty("all");
        var apps = all.EnumerateArray().Select(a => a.GetProperty("app").GetString()).ToList();
        Assert.Contains("chrome.exe", apps);
        Assert.Contains("explorer.exe", apps);
        Assert.Contains("WINWORD.EXE", apps);
        var chrome = all.EnumerateArray().First(a => a.GetProperty("app").GetString() == "chrome.exe");
        Assert.Equal(2, chrome.GetProperty("intervals").GetInt32());
        Assert.Equal(67, chrome.GetProperty("total_seconds").GetInt64());
        var titles = chrome.GetProperty("sample_titles").EnumerateArray().Select(t => t.GetString()).ToList();
        Assert.Contains("Sistem Informasi Pemerintahan Daerah - Penatausahaan", titles);
        // Per client.
        var byClient = doc.RootElement.GetProperty("by_client");
        Assert.Contains(_fixture.TestClientId, byClient.EnumerateArray().Select(c => c.GetProperty("client_id").GetString()).ToList());
    }

    [Fact]
    public async Task Auth_Returns401_WithoutLogin()
    {
        var rulesResp = await _fixture.AnonymousHttpClient.GetAsync("/rules");
        Assert.Equal(HttpStatusCode.Unauthorized, rulesResp.StatusCode);
        var invResp = await _fixture.AnonymousHttpClient.GetAsync("/inventory");
        Assert.Equal(HttpStatusCode.Unauthorized, invResp.StatusCode);
        var postResp = await _fixture.AnonymousHttpClient.PostAsync("/rules",
            new StringContent("{\"action\":\"upsert\",\"kind\":\"app\",\"pattern\":\"x.exe\",\"category\":\"kerja\"}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, postResp.StatusCode);
    }
}
