using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using WorkPulse.Server.Auth;
using WorkPulse.Server.Endpoints;
using WorkPulse.Server.Models;
using WorkPulse.Server.Services;
using WorkPulse.Server.Storage;
using Xunit;

namespace WorkPulse.Server.Tests;

/// <summary>
/// Tes perbaikan audit server+dashboard 2026-12-25, ronde 1: T1, T3, S2, S6.
/// Ditulis DULU terhadap kode lama (fase merah) — tiap tes di sini harus
/// GAGAL sebelum perbaikan dan LULUS sesudahnya.
/// </summary>
public class AuditFixesTests : IClassFixture<TestFixture>
{
    private readonly TestFixture _fixture;

    public AuditFixesTests(TestFixture fixture)
    {
        _fixture = fixture;
    }

    private static IngestResponseDto DeserializeResponse(string json)
    {
        return JsonSerializer.Deserialize<IngestResponseDto>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
        })!;
    }

    private sealed class IngestResponseDto
    {
        public int Accepted { get; set; }
        public int Duplicates { get; set; }
        public int Rejected { get; set; }
        public List<ErrorDto> Errors { get; set; } = new();
    }

    private sealed class ErrorDto
    {
        public int Index { get; set; }
        public string Reason { get; set; } = string.Empty;
    }

    private int CountJsonlLines(string clientId, string date)
    {
        var path = Path.Combine(_fixture.DataRoot, clientId, $"activity_{date}.jsonl");
        if (!File.Exists(path)) return 0;
        return File.ReadAllLines(path).Count(l => !string.IsNullOrWhiteSpace(l));
    }

    private string ReadJsonlFile(string clientId, string date)
    {
        var path = Path.Combine(_fixture.DataRoot, clientId, $"activity_{date}.jsonl");
        return File.Exists(path) ? File.ReadAllText(path) : string.Empty;
    }

    private async Task<(int StatusCode, string Body)> PostIngestRawAsync(string date, string body)
    {
        var response = await _fixture.HttpClient.PostAsync($"/ingest/{_fixture.TestClientId}/activity/{date}",
            new StringContent(body, Encoding.UTF8, "application/json"));
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static async Task<(int StatusCode, string Body)> ExecuteAsync(IResult result)
    {
        var context = new DefaultHttpContext();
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

    // ================= T1: state numerik di luar range =================

    [Theory]
    [InlineData(99, "2026-12-20")]
    [InlineData(6, "2026-12-19")]
    public async Task Ingest_NumericStateOutOfRange_RejectsPoisonRow_KeepsValid(int badState, string date)
    {
        var body = $$"""
            {"protocol_version":1,"lines":[
              {"start":"{{date}}T08:00:00.0000000+07:00","end":"{{date}}T08:00:10.0000000+07:00","dur":10,"state":{{badState}},"app":"bad.exe","title":"poison"},
              {"start":"{{date}}T08:00:10.0000000+07:00","end":"{{date}}T08:00:20.0000000+07:00","dur":10,"state":"active_app","app":"good.exe","title":"good"}
            ]}
            """;

        var (status, json) = await PostIngestRawAsync(date, body);

        Assert.Equal(200, status);
        var result = DeserializeResponse(json);
        Assert.Equal(1, result.Accepted);
        Assert.Equal(0, result.Duplicates);
        Assert.Equal(1, result.Rejected);
        Assert.Contains(result.Errors, e => e.Index == 0);

        Assert.Equal(1, CountJsonlLines(_fixture.TestClientId, date));
        Assert.Contains("good.exe", ReadJsonlFile(_fixture.TestClientId, date));
        Assert.DoesNotContain("bad.exe", ReadJsonlFile(_fixture.TestClientId, date));
    }

    [Fact]
    public async Task Ingest_OnlyPoisonRow_Returns200_Not500()
    {
        const string date = "2026-12-18";
        var body = """
            {"protocol_version":1,"lines":[
              {"start":"2026-12-18T08:00:00.0000000+07:00","end":"2026-12-18T08:00:10.0000000+07:00","dur":10,"state":99,"app":"bad.exe","title":"poison"}
            ]}
            """;

        var (status, json) = await PostIngestRawAsync(date, body);

        Assert.Equal(200, status);
        var result = DeserializeResponse(json);
        Assert.Equal(0, result.Accepted);
        Assert.Equal(1, result.Rejected);
        Assert.Equal(0, CountJsonlLines(_fixture.TestClientId, date));
    }

    // ================= T3: pesan 500 generik =================

    [Fact]
    public async Task Ingest_ProtocolVersionString_Returns400_Not500()
    {
        const string date = "2026-12-17";
        var (status, json) = await PostIngestRawAsync(date, """{"protocol_version":"1","lines":[]}""");

        Assert.Equal(400, status);
        Assert.DoesNotContain("InvalidOperationException", json);
        Assert.DoesNotContain("Internal:", json);
    }

    [Fact]
    public async Task Ingest_RootArray_ReturnsGeneric500_WithoutInternals()
    {
        const string date = "2026-12-17";
        var (status, json) = await PostIngestRawAsync(date, "[]");

        Assert.Equal(500, status);
        Assert.Contains("Internal server error", json);
        Assert.Contains("correlation_id", json);
        Assert.DoesNotContain("InvalidOperationException", json);
        Assert.DoesNotContain("Internal:", json);
        Assert.DoesNotContain("TryGetProperty", json);
    }

    [Fact]
    public async Task Ingest_LineExistsFailure_RejectsRow_Not500_NoLeak()
    {
        // Storage yang sudah di-Dispose: LineExists melempar
        // ObjectDisposedException. Sesuai T1, kegagalan storage per baris
        // menolak baris itu saja (200 + rejected), bukan 500-kan batch —
        // dan nama exception tidak boleh bocor ke client.
        var dir = Path.Combine(Path.GetTempPath(), $"wp-broken-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var brokenStorage = new SqliteStorage(Path.Combine(dir, "x.db"));
        brokenStorage.Dispose();

        var endpoints = new IngestEndpoint(
            new TokenStore(_fixture.TokensFile),
            new JsonlStorage(_fixture.DataRoot),
            brokenStorage,
            new LockManager(),
            NullLogger<IngestEndpoint>.Instance);

        var context = new DefaultHttpContext();
        context.RequestServices = new ServiceCollection().AddLogging().Configure<JsonOptions>(_ => { }).BuildServiceProvider();
        var body = """{"protocol_version":1,"lines":[{"start":"2026-12-17T08:00:00.0000000+07:00","end":"2026-12-17T08:00:10.0000000+07:00","dur":10,"state":"active_app","app":"a.exe","title":"t"}]}""";
        var bytes = Encoding.UTF8.GetBytes(body);
        context.Request.Body = new MemoryStream(bytes);
        context.Request.ContentLength = bytes.Length;
        context.Request.Headers.Authorization = $"Bearer {_fixture.TestToken}";

        var result = await endpoints.HandleAsync(_fixture.TestClientId, "activity", "2026-12-17", context.Request, CancellationToken.None);
        var (status, json) = await ExecuteAsync(result);

        Assert.Equal(200, status);
        var dto = DeserializeResponse(json);
        Assert.Equal(0, dto.Accepted);
        Assert.Equal(1, dto.Rejected);
        Assert.Contains(dto.Errors, e => e.Index == 0 && e.Reason.Contains("duplikat"));
        Assert.DoesNotContain("ObjectDisposedException", json);
        Assert.DoesNotContain("Sqlite", json);
    }

    [Fact]
    public async Task Live_SetClientConfig_CatchAll_ReturnsGeneric500()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"wp-broken-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var brokenStorage = new SqliteStorage(Path.Combine(dir, "x.db"));
        brokenStorage.Dispose();

        var endpoints = new LiveEndpoints(
            new TokenStore(_fixture.TokensFile),
            new LiveStateStore(),
            brokenStorage,
            NullLogger<LiveEndpoints>.Instance);

        var context = new DefaultHttpContext();
        context.RequestServices = new ServiceCollection().AddLogging().Configure<JsonOptions>(_ => { }).BuildServiceProvider();
        var bytes = Encoding.UTF8.GetBytes("""{"live_interval_ms":2000}""");
        context.Request.Body = new MemoryStream(bytes);
        context.Request.ContentLength = bytes.Length;

        var result = await endpoints.SetClientConfigAsync(_fixture.TestClientId, context.Request, CancellationToken.None);
        var (status, json) = await ExecuteAsync(result);

        Assert.Equal(500, status);
        Assert.Contains("Internal server error", json);
        Assert.Contains("correlation_id", json);
        Assert.DoesNotContain("ObjectDisposedException", json);
    }

    [Fact]
    public async Task ExceptionHandler_Middleware_ReturnsGeneric500_WithoutInternals()
    {
        // Aplikasi minimal yang memakai AppBuilder.UseGlobalExceptionHandler
        // + satu endpoint yang melempar (mensimulasikan endpoint tanpa catch-all).
        var builder = WebApplication.CreateBuilder(new[] { "--urls", "http://127.0.0.1:0" });
        builder.Services.AddLogging();
        var app = builder.Build();
        AppBuilder.UseGlobalExceptionHandler(app);
        app.MapGet("/boom", () => { throw new InvalidOperationException("rahasia-db-xyz"); });
        await app.StartAsync();
        try
        {
            var address = app.Urls.First();
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            var response = await client.GetAsync("/boom");
            var json = await response.Content.ReadAsStringAsync();

            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            Assert.Contains("Internal server error", json);
            Assert.Contains("correlation_id", json);
            Assert.DoesNotContain("InvalidOperationException", json);
            Assert.DoesNotContain("rahasia-db-xyz", json);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    // ================= S2: validasi dur/start/end =================

    [Fact]
    public async Task Ingest_DurMismatch_Rejected_ValidKept()
    {
        // Tanggal 2026-12-16 dipakai hanya tes ini (tes lain memakai 2026-12-21
        // untuk file JSONL yang sama — hitungan baris file harus unik per tes).
        const string date = "2026-12-16";
        var body = """
            {"protocol_version":1,"lines":[
              {"start":"2026-12-16T08:00:00.0000000+07:00","end":"2026-12-16T08:00:10.0000000+07:00","dur":999,"state":"active_app","app":"bad.exe","title":"dur bohong"},
              {"start":"2026-12-16T08:00:10.0000000+07:00","end":"2026-12-16T08:00:20.0000000+07:00","dur":10,"state":"active_app","app":"good.exe","title":"good"}
            ]}
            """;

        var (status, json) = await PostIngestRawAsync(date, body);

        Assert.Equal(200, status);
        var result = DeserializeResponse(json);
        Assert.Equal(1, result.Accepted);
        Assert.Equal(1, result.Rejected);
        Assert.Contains(result.Errors, e => e.Index == 0 && e.Reason.Contains("dur"));
        Assert.Equal(1, CountJsonlLines(_fixture.TestClientId, date));
    }

    [Fact]
    public async Task Ingest_DurWithinTolerance_Accepted()
    {
        // Data nyata client: dur = floor(span) — selisih < 1 dtk harus lolos.
        // Span 10,9 dtk dengan dur 10 dan dur 12 (selisih 1,1 dtk) juga lolos (±2 dtk).
        const string date = "2026-12-22";
        var body = """
            {"protocol_version":1,"lines":[
              {"start":"2026-12-22T08:00:00.0000000+07:00","end":"2026-12-22T08:00:10.9000000+07:00","dur":10,"state":"active_app","app":"a.exe","title":"floor"},
              {"start":"2026-12-22T08:00:10.9000000+07:00","end":"2026-12-22T08:00:21.8000000+07:00","dur":12,"state":"active_app","app":"b.exe","title":"toleransi"}
            ]}
            """;

        var (status, json) = await PostIngestRawAsync(date, body);

        Assert.Equal(200, status);
        var result = DeserializeResponse(json);
        Assert.Equal(2, result.Accepted);
        Assert.Equal(0, result.Rejected);
    }

    [Fact]
    public async Task Ingest_DurOffBy3_Rejected()
    {
        const string date = "2026-12-22";
        var body = """
            {"protocol_version":1,"lines":[
              {"start":"2026-12-22T09:00:00.0000000+07:00","end":"2026-12-22T09:00:10.0000000+07:00","dur":13,"state":"active_app","app":"bad.exe","title":"selisih 3 dtk"}
            ]}
            """;

        var (status, json) = await PostIngestRawAsync(date, body);

        Assert.Equal(200, status);
        var result = DeserializeResponse(json);
        Assert.Equal(0, result.Accepted);
        Assert.Equal(1, result.Rejected);
    }

    [Fact]
    public async Task Ingest_StartDateMismatch_Rejected()
    {
        const string date = "2026-12-21";
        var body = """
            {"protocol_version":1,"lines":[
              {"start":"2026-12-22T08:00:00.0000000+07:00","end":"2026-12-22T08:00:10.0000000+07:00","dur":10,"state":"active_app","app":"bad.exe","title":"tanggal salah"}
            ]}
            """;

        var (status, json) = await PostIngestRawAsync(date, body);

        Assert.Equal(200, status);
        var result = DeserializeResponse(json);
        Assert.Equal(0, result.Accepted);
        Assert.Equal(1, result.Rejected);
    }

    [Fact]
    public async Task Ingest_StartOutsideWindow_Rejected()
    {
        // Route 2026-12-21: start 2 hari sebelumnya, dan end 2 hari sesudahnya — keduanya di luar ±1 hari.
        const string date = "2026-12-21";
        var body = """
            {"protocol_version":1,"lines":[
              {"start":"2026-12-19T08:00:00.0000000+07:00","end":"2026-12-19T08:00:10.0000000+07:00","dur":10,"state":"active_app","app":"bad.exe","title":"terlalu lama"},
              {"start":"2026-12-21T23:00:00.0000000+07:00","end":"2026-12-23T00:30:00.0000000+07:00","dur":5400,"state":"active_app","app":"bad2.exe","title":"end route+2"}
            ]}
            """;

        var (status, json) = await PostIngestRawAsync(date, body);

        Assert.Equal(200, status);
        var result = DeserializeResponse(json);
        Assert.Equal(0, result.Accepted);
        Assert.Equal(2, result.Rejected);
    }

    [Fact]
    public async Task Ingest_CrossMidnightEnd_WithinWindow_Accepted()
    {
        // Interval yang mulai 23:59 tanggal route dan berakhir 00:05 keesokan
        // hari adalah sah (end masih dalam route+1 hari).
        const string date = "2026-12-21";
        var body = """
            {"protocol_version":1,"lines":[
              {"start":"2026-12-21T23:59:00.0000000+07:00","end":"2026-12-22T00:05:00.0000000+07:00","dur":360,"state":"active_app","app":"good.exe","title":"lewat tengah malam"}
            ]}
            """;

        // Baris ini end-nya 2026-12-22 00:05 WIB — di masa lalu (hari ini 25 Des),
        // jadi lolos juga aturan "tidak di masa depan".
        var (status, json) = await PostIngestRawAsync(date, body);

        Assert.Equal(200, status);
        var result = DeserializeResponse(json);
        Assert.Equal(1, result.Accepted);
        Assert.Equal(0, result.Rejected);
    }

    [Fact]
    public async Task Ingest_FutureLine_Rejected()
    {
        // Tahun 9999: selalu di masa depan kapan pun tes dijalankan.
        const string date = "9999-01-01";
        var body = """
            {"protocol_version":1,"lines":[
              {"start":"9999-01-01T08:00:00.0000000+07:00","end":"9999-01-01T08:00:10.0000000+07:00","dur":10,"state":"active_app","app":"bad.exe","title":"masa depan"}
            ]}
            """;

        var (status, json) = await PostIngestRawAsync(date, body);

        Assert.Equal(200, status);
        var result = DeserializeResponse(json);
        Assert.Equal(0, result.Accepted);
        Assert.Equal(1, result.Rejected);
    }

    [Fact]
    public async Task Ingest_AppTitleTooLong_Rejected_AtLimit_Accepted()
    {
        const string date = "2026-12-22";
        var app513 = new string('a', 513);
        var title1025 = new string('t', 1025);
        var app512 = new string('a', 512);
        var title1024 = new string('t', 1024);
        var body = JsonSerializer.Serialize(new
        {
            protocol_version = 1,
            lines = new[]
            {
                new { start = "2026-12-22T10:00:00.0000000+07:00", end = "2026-12-22T10:00:10.0000000+07:00", dur = 10, state = "active_app", app = app513, title = "x" },
                new { start = "2026-12-22T10:00:10.0000000+07:00", end = "2026-12-22T10:00:20.0000000+07:00", dur = 10, state = "active_app", app = "b.exe", title = title1025 },
                new { start = "2026-12-22T10:00:20.0000000+07:00", end = "2026-12-22T10:00:30.0000000+07:00", dur = 10, state = "active_app", app = app512, title = title1024 },
            }
        });

        var (status, json) = await PostIngestRawAsync(date, body);

        Assert.Equal(200, status);
        var result = DeserializeResponse(json);
        Assert.Equal(1, result.Accepted);
        Assert.Equal(2, result.Rejected);
        Assert.Contains(result.Errors, e => e.Index == 0);
        Assert.Contains(result.Errors, e => e.Index == 1);
    }

    // ================= S6: GetLatest memakai tanggal WIB =================

    [Fact]
    public void ServerTime_Today_WithJakartaOverride_At0100Wib_ReturnsWibDate()
    {
        // 01:00 WIB 25 Des = 18:00 UTC 24 Des. "Hari ini" harus 25 Des (WIB), bukan 24 Des (UTC).
        // (Dulu JakartaTime.Today; sekarang ServerTime dengan override Asia/Jakarta.)
        var time = new ServerTime(null);
        Assert.True(time.TrySetOverride("Asia/Jakarta", out _));
        var at0100Wib = new DateTimeOffset(2026, 12, 24, 18, 0, 0, TimeSpan.Zero);
        Assert.Equal(new DateOnly(2026, 12, 25), time.Today(at0100Wib));

        // Batas hari: 00:00 WIB 25 Des = 17:00 UTC 24 Des -> 25 Des.
        var at0000Wib = new DateTimeOffset(2026, 12, 24, 17, 0, 0, TimeSpan.Zero);
        Assert.Equal(new DateOnly(2026, 12, 25), time.Today(at0000Wib));

        // 23:59:59 WIB 24 Des = 16:59:59 UTC 24 Des -> masih 24 Des.
        var at2359Wib = new DateTimeOffset(2026, 12, 24, 16, 59, 59, TimeSpan.Zero);
        Assert.Equal(new DateOnly(2026, 12, 24), time.Today(at2359Wib));
    }

    [Fact]
    public void ServerTime_Zone_WithJakartaOverride_IsUtcPlus7()
    {
        // Membuktikan ID "Asia/Jakarta" resolve di Linux (viculus + container).
        var time = new ServerTime(null);
        Assert.True(time.TrySetOverride("Asia/Jakarta", out _));
        Assert.Equal(TimeSpan.FromHours(7), time.Zone.BaseUtcOffset);
        // WIB tidak punya DST: offset harus sama sepanjang tahun.
        // (Catatan: SupportsDaylightSavingTime TIDAK dipakai di sini — di Linux
        // .NET mensintesis adjustment rules dari histori TZif sehingga properti
        // itu True meski semua DaylightDelta-nya 0.)
        Assert.Equal(TimeSpan.FromHours(7), time.Zone.GetUtcOffset(new DateTimeOffset(2026, 1, 15, 12, 0, 0, TimeSpan.Zero)));
        Assert.Equal(TimeSpan.FromHours(7), time.Zone.GetUtcOffset(new DateTimeOffset(2026, 7, 15, 12, 0, 0, TimeSpan.Zero)));
        Assert.False(time.Zone.IsDaylightSavingTime(DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task GetLatestAt_WibDate_ReturnsRowsForWibDate_NotUtcDate()
    {
        // Baris-baris tanggal WIB 2026-12-25 (di-upload lewat HTTP seperti biasa).
        const string date = "2026-12-25";
        var body = """
            {"protocol_version":1,"lines":[
              {"start":"2026-12-25T01:00:00.0000000+07:00","end":"2026-12-25T01:00:30.0000000+07:00","dur":30,"state":"active_app","app":"chrome.exe","title":"Dini hari WIB"}
            ]}
            """;
        var (status, _) = await PostIngestRawAsync(date, body);
        Assert.Equal(200, status);

        var endpoints = new ReadEndpoints(
            _fixture.SqliteStorage,
            new JsonlStorage(_fixture.DataRoot),
            new TokenStore(_fixture.TokensFile));

        var (status25, json25) = await ExecuteAsync(endpoints.GetLatestAt(_fixture.TestClientId, new DateOnly(2026, 12, 25)));
        Assert.Equal(200, status25);
        Assert.Contains("Dini hari WIB", json25);

        var (status24, _) = await ExecuteAsync(endpoints.GetLatestAt(_fixture.TestClientId, new DateOnly(2026, 12, 24)));
        Assert.Equal(404, status24);
    }

    [Fact]
    public void StorageWindow_WibDay_IncludesBoundaryRows()
    {
        // Jendela GetLatestToday/GetTimeline untuk tanggal WIB D harus memuat
        // baris yang start-nya 00:30 WIB dan 23:59:59.9999999 WIB pada tanggal D,
        // dan TIDAK memuat baris 23:30 WIB tanggal D-1.
        const string client = "s6-window-client";
        var storage = _fixture.SqliteStorage;

        storage.InsertLine(client, new ActivityLine
        {
            Start = DateTimeOffset.Parse("2026-12-25T00:30:00.0000000+07:00"),
            End = DateTimeOffset.Parse("2026-12-25T00:30:10.0000000+07:00"),
            Dur = 10,
            State = ComputerState.ActiveApp,
            App = "a.exe",
            Title = "pagi"
        });
        storage.InsertLine(client, new ActivityLine
        {
            Start = DateTimeOffset.Parse("2026-12-25T23:59:59.9999999+07:00"),
            End = DateTimeOffset.Parse("2026-12-26T00:00:09.9999999+07:00"),
            Dur = 10,
            State = ComputerState.ActiveApp,
            App = "b.exe",
            Title = "tengah malam"
        });
        storage.InsertLine(client, new ActivityLine
        {
            Start = DateTimeOffset.Parse("2026-12-24T23:30:00.0000000+07:00"),
            End = DateTimeOffset.Parse("2026-12-24T23:30:10.0000000+07:00"),
            Dur = 10,
            State = ComputerState.ActiveApp,
            App = "c.exe",
            Title = "kemarin malam"
        });

        var latest25 = storage.GetLatestToday(client, "2026-12-25");
        Assert.NotNull(latest25);
        Assert.Equal("tengah malam", latest25.Title);

        var timeline25 = storage.GetTimeline(client, "2026-12-25");
        Assert.Equal(2, timeline25.Count);
        Assert.Contains(timeline25, l => l.Title == "pagi");
        Assert.Contains(timeline25, l => l.Title == "tengah malam");

        var timeline24 = storage.GetTimeline(client, "2026-12-24");
        Assert.Single(timeline24);
        Assert.Equal("kemarin malam", timeline24[0].Title);
    }
}
