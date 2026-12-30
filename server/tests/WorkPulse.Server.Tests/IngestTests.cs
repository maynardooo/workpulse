using System.Collections.Generic;
using System.Net;
using System.Text;
using System.Text.Json;
using WorkPulse.Server.Models;
using Xunit;

namespace WorkPulse.Server.Tests;

public class IngestTests : IClassFixture<TestFixture>
{
    private readonly TestFixture _fixture;

    public IngestTests(TestFixture fixture)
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

    private static ActivityLine MakeLine(
        string start, string end, int dur, string state, string app, string title)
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

    private string GetJsonlPath(string clientId, string date)
    {
        return Path.Combine(_fixture.DataRoot, clientId, $"activity_{date}.jsonl");
    }

    private string ReadJsonlFile(string clientId, string date)
    {
        var path = GetJsonlPath(clientId, date);
        return File.Exists(path) ? File.ReadAllText(path) : string.Empty;
    }

    private int CountJsonlLines(string clientId, string date)
    {
        var path = GetJsonlPath(clientId, date);
        if (!File.Exists(path)) return 0;
        return File.ReadAllLines(path).Count(l => !string.IsNullOrWhiteSpace(l));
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

    [Fact]
    public async Task Ingest_ValidBatch_AppendsJsonlAndSqlite()
    {
        var date = "2026-12-23";
        var lines = new List<ActivityLine>
        {
            MakeLine("2026-12-23T04:18:25.0000000+07:00", "2026-12-23T04:18:36.7030000+07:00", 11, "active_app", "chrome.exe", "Rain Sounds | YouTube"),
            MakeLine("2026-12-23T04:18:36.7030000+07:00", "2026-12-23T04:19:00.0000000+07:00", 23, "desktop_idle", "explorer.exe", "")
        };
        var body = MakeEnvelope(lines);

        var response = await _fixture.HttpClient.PostAsync($"/ingest/{_fixture.TestClientId}/activity/{date}",
            new StringContent(body, Encoding.UTF8, "application/json"));

        var responseText = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var result = DeserializeResponse(responseText);
        Assert.Equal(2, result.Accepted);
        Assert.Equal(0, result.Duplicates);
        Assert.Equal(0, result.Rejected);

        Assert.Equal(2, CountJsonlLines(_fixture.TestClientId, date));

        var jsonlContent = ReadJsonlFile(_fixture.TestClientId, date);
        Assert.Contains("active_app", jsonlContent);
        Assert.Contains("chrome.exe", jsonlContent);
    }

    // Batas zona waktu (CI #2): baris 01:00+07:00 jatuh di hari UTC
    // sebelumnya, tapi tanggal kalendernya dalam offset sendiri sama
    // dengan tanggal route — harus diterima walau zona server UTC.
    [Fact]
    public async Task Ingest_EarlyMorningLine_AcceptedWhenServerZoneIsUtc()
    {
        var date = "2026-12-21";
        var lines = new List<ActivityLine>
        {
            MakeLine("2026-12-21T01:00:00.0000000+07:00", "2026-12-21T01:00:10.0000000+07:00", 10, "active_app", "chrome.exe", "Boundary")
        };
        var body = MakeEnvelope(lines);

        var response = await _fixture.HttpClient.PostAsync($"/ingest/{_fixture.TestClientId}/activity/{date}",
            new StringContent(body, Encoding.UTF8, "application/json"));

        var responseText = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var result = DeserializeResponse(responseText);
        Assert.Equal(1, result.Accepted);
        Assert.Equal(0, result.Rejected);
    }

    [Fact]
    public async Task Ingest_SameBatchTwice_SecondIsAllDuplicates()
    {
        var date = "2026-12-24";
        var lines = new List<ActivityLine>
        {
            MakeLine("2026-12-24T08:00:00.0000000+07:00", "2026-12-24T08:00:10.0000000+07:00", 10, "active_app", "app.exe", "title")
        };
        var body = MakeEnvelope(lines);

        var resp1 = await _fixture.HttpClient.PostAsync($"/ingest/{_fixture.TestClientId}/activity/{date}",
            new StringContent(body, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, resp1.StatusCode);

        var resp2 = await _fixture.HttpClient.PostAsync($"/ingest/{_fixture.TestClientId}/activity/{date}",
            new StringContent(body, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, resp2.StatusCode);

        var json2 = await resp2.Content.ReadAsStringAsync();
        var result2 = DeserializeResponse(json2);
        Assert.Equal(1, result2.Duplicates);
        Assert.Equal(0, result2.Accepted);

        Assert.Equal(1, CountJsonlLines(_fixture.TestClientId, date));
    }

    [Fact]
    public async Task Ingest_MalformedLines_RejectedWithIndex()
    {
        var date = "2026-12-25";
        var lines = new List<object>
        {
            new { start = "2026-12-25T08:00:00.0000000+07:00", end = "2026-12-25T08:00:10.0000000+07:00", dur = 10, state = "active_app", app = "good.exe", title = "good title" },
            new { start = "2026-12-25T08:00:10.0000000+07:00", end = "2026-12-25T08:00:05.0000000+07:00", dur = -5, state = "active_app", app = "bad.exe", title = "end before start" },
            new { start = "2026-12-25T08:00:20.0000000+07:00", end = "2026-12-25T08:00:30.0000000+07:00", dur = 10, state = "invalid_state", app = "app.exe", title = "title" }
        };
        var body = JsonSerializer.Serialize(new { protocol_version = 1, lines }, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
        });

        var response = await _fixture.HttpClient.PostAsync($"/ingest/{_fixture.TestClientId}/activity/{date}",
            new StringContent(body, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadAsStringAsync();
        var result = DeserializeResponse(json);

        Assert.Equal(1, result.Accepted);
        Assert.Equal(0, result.Duplicates);
        Assert.Equal(2, result.Rejected);
        Assert.Equal(2, result.Errors.Count);
        Assert.Contains(result.Errors, e => e.Index == 1 && e.Reason.Contains("end"));
        Assert.Contains(result.Errors, e => e.Index == 2);

        Assert.Equal(1, CountJsonlLines(_fixture.TestClientId, date));
    }

    [Fact]
    public async Task Ingest_MissingToken_Returns401()
    {
        var date = "2026-12-26";
        var lines = new List<ActivityLine>
        {
            MakeLine("2026-12-26T08:00:00.0000000+07:00", "2026-12-26T08:00:10.0000000+07:00", 10, "active_app", "app.exe", "title")
        };
        var body = MakeEnvelope(lines);

        var request = new HttpRequestMessage(HttpMethod.Post, $"/ingest/{_fixture.TestClientId}/activity/{date}")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        var response = await _fixture.AnonymousHttpClient.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Ingest_UnknownClientOrBadToken_Returns401()
    {
        var date = "2026-12-27";
        var lines = new List<ActivityLine>
        {
            MakeLine("2026-12-27T08:00:00.0000000+07:00", "2026-12-27T08:00:10.0000000+07:00", 10, "active_app", "app.exe", "title")
        };
        var body = MakeEnvelope(lines);

        var request1 = new HttpRequestMessage(HttpMethod.Post, $"/ingest/{_fixture.TestClientId}/activity/{date}")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        request1.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "wrong-token");
        var resp1 = await _fixture.HttpClient.SendAsync(request1);
        Assert.Equal(HttpStatusCode.Unauthorized, resp1.StatusCode);

        var request2 = new HttpRequestMessage(HttpMethod.Post, $"/ingest/unknown-client/activity/{date}")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        request2.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _fixture.TestToken);
        var resp2 = await _fixture.HttpClient.SendAsync(request2);
        Assert.Equal(HttpStatusCode.Unauthorized, resp2.StatusCode);
    }

    [Fact]
    public async Task Ingest_UnknownProtocolVersion_Returns400()
    {
        var date = "2026-12-28";
        var envelope = new { protocol_version = 2, lines = new List<object>() };
        var body = JsonSerializer.Serialize(envelope);

        var response = await _fixture.HttpClient.PostAsync($"/ingest/{_fixture.TestClientId}/activity/{date}",
            new StringContent(body, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Ingest_UnknownArtifactType_Returns400()
    {
        var date = "2026-12-29";
        var lines = new List<ActivityLine>
        {
            MakeLine("2026-12-29T08:00:00.0000000+07:00", "2026-12-29T08:00:10.0000000+07:00", 10, "active_app", "app.exe", "title")
        };
        var body = MakeEnvelope(lines);

        var response = await _fixture.AnonymousHttpClient.PostAsync($"/ingest/{_fixture.TestClientId}/notactivity/{date}",
            new StringContent(body, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Ingest_BatchOver500_Returns413()
    {
        var date = "2026-12-30";
        var lines = Enumerable.Range(0, 501).Select(i => MakeLine(
            "2026-12-30T08:00:00.0000000+07:00",
            "2026-12-30T08:00:10.0000000+07:00",
            10, "active_app", $"app{i}.exe", $"title {i}")).ToList();
        var body = MakeEnvelope(lines);

        var response = await _fixture.HttpClient.PostAsync($"/ingest/{_fixture.TestClientId}/activity/{date}",
            new StringContent(body, Encoding.UTF8, "application/json"));

        Assert.Equal((HttpStatusCode)413, response.StatusCode);
    }

    [Fact]
    public async Task Ingest_ConcurrentBatchesSameClientDate_NoLossNoCorruption()
    {
        // Tanggal harus di masa lalu: aturan S2 menolak baris di masa depan.
        var date = "2026-12-22";
        var batchSize = 50;
        var batchCount = 5;

        var tasks = Enumerable.Range(0, batchCount).Select(async batchIndex =>
        {
            var lines = Enumerable.Range(0, batchSize).Select(i => MakeLine(
                "2026-12-22T08:00:00.0000000+07:00",
                "2026-12-22T08:00:10.0000000+07:00",
                10, "active_app", $"concurrent_app_{batchIndex}_{i}.exe", $"concurrent title {batchIndex}_{i}")).ToList();
            var body = MakeEnvelope(lines);
            var response = await _fixture.HttpClient.PostAsync($"/ingest/{_fixture.TestClientId}/activity/{date}",
                new StringContent(body, Encoding.UTF8, "application/json"));
            return response;
        });

        var responses = await Task.WhenAll(tasks);
        foreach (var resp in responses)
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }

        var totalExpected = batchSize * batchCount;
        Assert.Equal(totalExpected, CountJsonlLines(_fixture.TestClientId, date));
    }
}
