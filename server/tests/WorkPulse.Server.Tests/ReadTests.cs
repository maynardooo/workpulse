using System.Collections.Generic;
using System.Net;
using System.Text;
using System.Text.Json;
using WorkPulse.Server.Models;
using WorkPulse.Server.Services;
using Xunit;

namespace WorkPulse.Server.Tests;

public class ReadTests : IClassFixture<TestFixture>
{
    private readonly TestFixture _fixture;

    public ReadTests(TestFixture fixture)
    {
        _fixture = fixture;
    }

    private static string MakeEnvelope(List<ActivityLine> lines, int protocolVersion = 1)
    {
        var envelope = new { protocol_version = protocolVersion, lines };
        return JsonSerializer.Serialize(envelope, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) }
        });
    }

    private static ActivityLine MakeLine(string start, string end, int dur, string state, string app, string title)
    {
        return new ActivityLine
        {
            Start = DateTimeOffset.Parse(start),
            End = DateTimeOffset.Parse(end),
            Dur = dur,
            State = ParseState(state),
            App = app,
            Title = title
        };
    }

    private static ComputerState ParseState(string s) => s switch
    {
        "boot_login_screen" => ComputerState.BootLoginScreen,
        "desktop_idle" => ComputerState.DesktopIdle,
        "active_app" => ComputerState.ActiveApp,
        "locked" => ComputerState.Locked,
        "sleep_hibernate" => ComputerState.SleepHibernate,
        "shutdown" => ComputerState.Shutdown,
        _ => throw new ArgumentException($"Unknown state: {s}")
    };

    [Fact]
    public async Task Health_ReturnsOk()
    {
        var response = await _fixture.HttpClient.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadAsStringAsync();
        Assert.Contains("\"status\":\"ok\"", json);
    }

    [Fact]
    public async Task Clients_LastSeen_UpdatesOnIngest()
    {
        var date = "2026-12-23";
        var clientsBefore = await _fixture.HttpClient.GetAsync("/clients");
        Assert.DoesNotContain(_fixture.TestClientId, await clientsBefore.Content.ReadAsStringAsync());
        var lines = new List<ActivityLine>
        {
            MakeLine("2026-12-23T04:18:25.0000000+07:00", "2026-12-23T04:18:36.7030000+07:00", 11, "active_app", "chrome.exe", "Rain Sounds | YouTube")
        };
        var body = MakeEnvelope(lines);
        var ingestResp = await _fixture.HttpClient.PostAsync($"/ingest/{_fixture.TestClientId}/activity/{date}",
            new StringContent(body, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, ingestResp.StatusCode);
        var clientsAfter = await _fixture.HttpClient.GetAsync("/clients");
        var jsonAfter = await clientsAfter.Content.ReadAsStringAsync();
        Assert.Contains(_fixture.TestClientId, jsonAfter);
        Assert.Contains("last_seen", jsonAfter);
    }

    [Fact]
    public async Task Latest_ReturnsLastLine()
    {
        // Jendela gagal 00:00-07:00 WIB: tanggal UTC (kemarin) != tanggal WIB
        // (hari ini). `/latest` memakai tanggal WIB (ReadEndpoints.cs:354),
        // jadi tanggal route dan stempel baris harus WIB juga — dengan offset
        // +07:00, karena GetLatestToday membandingkan string `start`/`end` dengan
        // jendela WIB +07:00 (SqliteStorage.cs:317-332, komentar S6). Akhir
        // baris = `now` (WIB) agar tidak melewati batas masa depan ingest
        // (IngestEndpoint.cs:232, +5 mnt). Selisih durasi dipertahankan dari
        // versi lama (11,703 dtk dan 23,297 dtk; toleransi 2 dtk).
        var now = DateTimeOffset.UtcNow;
        // Zona efektif server di fixture adalah deteksi lokal (viculus WIB);
        // hitung tanggal/jendela dengan ServerTime override Asia/Jakarta
        // supaya deterministik (dulu JakartaTime).
        var serverTime = new ServerTime(null);
        Assert.True(serverTime.TrySetOverride("Asia/Jakarta", out _));
        var today = serverTime.Today(now).ToString("yyyy-MM-dd");
        var end2 = TimeZoneInfo.ConvertTime(now, serverTime.Zone);
        var start2 = end2.AddSeconds(-23.297);
        var end1 = start2;
        var start1 = end1.AddSeconds(-11.703);
        var lines = new List<ActivityLine>
        {
            MakeLine(start1.ToString("O"), end1.ToString("O"), 11, "active_app", "chrome.exe", "First"),
            MakeLine(start2.ToString("O"), end2.ToString("O"), 23, "desktop_idle", "explorer.exe", "Second")
        };
        var body = MakeEnvelope(lines);
        await _fixture.HttpClient.PostAsync($"/ingest/{_fixture.TestClientId}/activity/{today}",
            new StringContent(body, Encoding.UTF8, "application/json"));
        var latestResp = await _fixture.HttpClient.GetAsync($"/clients/{_fixture.TestClientId}/latest");
        Assert.Equal(HttpStatusCode.OK, latestResp.StatusCode);
        var latestJson = await latestResp.Content.ReadAsStringAsync();
        Assert.Contains("Second", latestJson);
        Assert.Contains("explorer.exe", latestJson);
    }

    [Fact]
    public async Task Latest_Returns404_WhenNoDataToday()
    {
        // Client yang tidak pernah ingest: hasilnya harus 404 apa pun urutan
        // eksekusi tes lain di class ini (fixture dipakai bersama, dan
        // Latest_ReturnsLastLine meng-ingest data hari ini untuk TestClientId).
        // Tanpa cookie admin, route ini 401 — jadi pakai HttpClient yang sudah
        // login (lihat TestFixture); 404 untuk client tanpa data diuji di AuthTests.
        var latestResp = await _fixture.HttpClient.GetAsync("/clients/no-data-client/latest");
        Assert.Equal(HttpStatusCode.NotFound, latestResp.StatusCode);
    }

    [Fact]
    public async Task Timeline_ReturnsDayLines()
    {
        var date = "2026-12-23";
        var lines = new List<ActivityLine>
        {
            MakeLine("2026-12-23T04:18:25.0000000+07:00", "2026-12-23T04:18:36.7030000+07:00", 11, "active_app", "chrome.exe", "First"),
            MakeLine("2026-12-23T04:19:00.0000000+07:00", "2026-12-23T04:19:30.0000000+07:00", 30, "desktop_idle", "explorer.exe", "Second")
        };
        var body = MakeEnvelope(lines);
        await _fixture.HttpClient.PostAsync($"/ingest/{_fixture.TestClientId}/activity/{date}",
            new StringContent(body, Encoding.UTF8, "application/json"));
        var timelineResp = await _fixture.HttpClient.GetAsync($"/clients/{_fixture.TestClientId}/timeline?date={date}");
        Assert.Equal(HttpStatusCode.OK, timelineResp.StatusCode);
        var timelineJson = await timelineResp.Content.ReadAsStringAsync();
        Assert.Contains("chrome.exe", timelineJson);
        Assert.Contains("explorer.exe", timelineJson);
    }

    [Fact]
    public async Task Timeline_InvalidDate_Returns400()
    {
        // Tanpa cookie admin, route ini 401 — pakai HttpClient yang sudah login;
        // perilaku 401 tanpa cookie diuji di AuthTests.
        var timelineResp = await _fixture.HttpClient.GetAsync($"/clients/{_fixture.TestClientId}/timeline?date=not-a-date");
        Assert.Equal(HttpStatusCode.BadRequest, timelineResp.StatusCode);
    }
}
