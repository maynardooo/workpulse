using System.Net;
using System.Text;
using System.Text.Json;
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
/// Tes TimeSync server: parse field clock_* di POST /live, persistensi
/// offset jam (client_clock_offsets), GetLive/GetClients/GetConfig memuat
/// field clock_*, dan POST /admin/clock-threshold.
/// </summary>
public class ClockOffsetTests : IClassFixture<TestFixture>
{
    private readonly TestFixture _fixture;

    public ClockOffsetTests(TestFixture fixture)
    {
        _fixture = fixture;
    }

    private const string ValidClockJson =
        "\"clock_offset_seconds\":120.5,"
        + "\"clock_last_client_time\":\"2026-12-30T00:00:00Z\","
        + "\"clock_server_time\":\"2026-12-29T23:58:00Z\","
        + "\"clock_threshold_seconds\":60,"
        + "\"clock_exceeds_threshold\":true,"
        + "\"clock_sync_status\":\"ahead\"";

    private static string LiveBodyWithClock(string clockFields) =>
        "{\"state\":1,\"app\":\"chrome.exe\",\"title\":\"T\",\"since\":\"2026-12-30T00:00:00Z\","
        + clockFields + "}";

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

    // ---------- TryParseLivePayload: field clock ----------

    [Fact]
    public void TryParseLivePayload_ValidClockFields_Parsed()
    {
        var ok = LiveEndpoints.TryParseLivePayload("c1", LiveBodyWithClock(ValidClockJson), out var state, out _);

        Assert.True(ok);
        Assert.NotNull(state!.ClockOffset);
        Assert.Equal("c1", state.ClockOffset!.ClientId);
        Assert.Equal(120.5, state.ClockOffset.OffsetSeconds);
        Assert.Equal(DateTimeOffset.Parse("2026-12-30T00:00:00Z"), state.ClockOffset.ClientTime);
        Assert.Equal(DateTimeOffset.Parse("2026-12-29T23:58:00Z"), state.ClockOffset.ServerTime);
        Assert.Equal(60, state.ClockOffset.ThresholdSeconds);
        Assert.True(state.ClockOffset.ExceedsThreshold);
        Assert.Equal("ahead", state.ClockOffset.SyncStatus);
    }

    [Fact]
    public void TryParseLivePayload_NoClockFields_ClockOffsetNull()
    {
        var ok = LiveEndpoints.TryParseLivePayload("c1",
            "{\"state\":1,\"app\":\"a\",\"title\":\"t\",\"since\":\"2026-12-30T00:00:00Z\"}", out var state, out _);

        Assert.True(ok);
        Assert.Null(state!.ClockOffset);
    }

    [Theory]
    [InlineData("\"clock_offset_seconds\":86401," + "\"clock_last_client_time\":\"2026-12-30T00:00:00Z\"," + "\"clock_server_time\":\"2026-12-29T23:58:00Z\"," + "\"clock_threshold_seconds\":60," + "\"clock_exceeds_threshold\":true," + "\"clock_sync_status\":\"ahead\"")]
    [InlineData("\"clock_offset_seconds\":-86401," + "\"clock_last_client_time\":\"2026-12-30T00:00:00Z\"," + "\"clock_server_time\":\"2026-12-29T23:58:00Z\"," + "\"clock_threshold_seconds\":60," + "\"clock_exceeds_threshold\":true," + "\"clock_sync_status\":\"ahead\"")]
    [InlineData("\"clock_offset_seconds\":\"120\"," + "\"clock_last_client_time\":\"2026-12-30T00:00:00Z\"," + "\"clock_server_time\":\"2026-12-29T23:58:00Z\"," + "\"clock_threshold_seconds\":60," + "\"clock_exceeds_threshold\":true," + "\"clock_sync_status\":\"ahead\"")]
    [InlineData("\"clock_offset_seconds\":120," + "\"clock_last_client_time\":\"2026-12-30T00:00:00Z\"," + "\"clock_server_time\":\"2026-12-29T23:58:00Z\"," + "\"clock_threshold_seconds\":0," + "\"clock_exceeds_threshold\":true," + "\"clock_sync_status\":\"ahead\"")]
    [InlineData("\"clock_offset_seconds\":120," + "\"clock_last_client_time\":\"2026-12-30T00:00:00Z\"," + "\"clock_server_time\":\"2026-12-29T23:58:00Z\"," + "\"clock_threshold_seconds\":3601," + "\"clock_exceeds_threshold\":true," + "\"clock_sync_status\":\"ahead\"")]
    [InlineData("\"clock_offset_seconds\":120," + "\"clock_last_client_time\":\"2026-12-30T00:00:00Z\"," + "\"clock_server_time\":\"2026-12-29T23:58:00Z\"," + "\"clock_threshold_seconds\":60," + "\"clock_exceeds_threshold\":true," + "\"clock_sync_status\":\"cepat\"")]
    [InlineData("\"clock_offset_seconds\":120," + "\"clock_last_client_time\":\"bukan-tanggal\"," + "\"clock_server_time\":\"2026-12-29T23:58:00Z\"," + "\"clock_threshold_seconds\":60," + "\"clock_exceeds_threshold\":true," + "\"clock_sync_status\":\"ahead\"")]
    [InlineData("\"clock_offset_seconds\":120," + "\"clock_last_client_time\":\"2026-12-30T00:00:00Z\"," + "\"clock_server_time\":\"2026-12-29T23:58:00Z\"," + "\"clock_threshold_seconds\":60," + "\"clock_exceeds_threshold\":\"ya\"," + "\"clock_sync_status\":\"ahead\"")]
    [InlineData("\"clock_offset_seconds\":120," + "\"clock_last_client_time\":\"2026-12-30T00:00:00Z\"," + "\"clock_threshold_seconds\":60," + "\"clock_exceeds_threshold\":true," + "\"clock_sync_status\":\"ahead\"")]
    public void TryParseLivePayload_InvalidClockFields_IgnoredNotError(string clockFields)
    {
        var ok = LiveEndpoints.TryParseLivePayload("c1", LiveBodyWithClock(clockFields), out var state, out _);

        Assert.True(ok);
        Assert.Null(state!.ClockOffset);
    }

    // ---------- SqliteStorage: client_clock_offsets ----------

    [Fact]
    public void SqliteStorage_ClockOffset_SetGet_Upsert()
    {
        var storage = _fixture.SqliteStorage;
        var clientId = "clock-unit-" + Guid.NewGuid().ToString("N");

        Assert.Null(storage.GetClockOffset(clientId));

        var first = new ClockOffset
        {
            ClientId = clientId,
            OffsetSeconds = 120.5,
            ClientTime = DateTimeOffset.Parse("2026-12-30T00:00:00Z"),
            ServerTime = DateTimeOffset.Parse("2026-12-29T23:58:00Z"),
            ThresholdSeconds = 60,
            ExceedsThreshold = true,
            SyncStatus = "ahead",
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        storage.SetClockOffset(first);

        var got = storage.GetClockOffset(clientId);
        Assert.NotNull(got);
        Assert.Equal(120.5, got!.OffsetSeconds);
        Assert.Equal(first.ClientTime, got.ClientTime);
        Assert.Equal(first.ServerTime, got.ServerTime);
        Assert.Equal(60, got.ThresholdSeconds);
        Assert.True(got.ExceedsThreshold);
        Assert.Equal("ahead", got.SyncStatus);

        var second = first with { OffsetSeconds = -30, SyncStatus = "synced", ExceedsThreshold = false };
        storage.SetClockOffset(second);
        var got2 = storage.GetClockOffset(clientId);
        Assert.Equal(-30, got2!.OffsetSeconds);
        Assert.Equal("synced", got2.SyncStatus);
        Assert.False(got2.ExceedsThreshold);

        var all = storage.GetClockOffsets();
        Assert.True(all.ContainsKey(clientId));
        Assert.Equal(-30, all[clientId].OffsetSeconds);
    }

    // ---------- HTTP: POST /live -> GET /live ----------

    [Fact]
    public async Task LivePost_WithClockFields_GetLiveIncludesClock()
    {
        var post = await _fixture.HttpClient.PostAsync($"/live/{_fixture.TestClientId}",
            new StringContent(LiveBodyWithClock(ValidClockJson), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, post.StatusCode);

        var get = await _fixture.HttpClient.GetAsync($"/clients/{_fixture.TestClientId}/live");
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        using var doc = JsonDocument.Parse(await get.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        Assert.Equal(120.5, root.GetProperty("clock_offset_seconds").GetDouble());
        Assert.Equal(DateTimeOffset.Parse("2026-12-30T00:00:00Z"),
            DateTimeOffset.Parse(root.GetProperty("clock_last_client_time").GetString()!));
        Assert.Equal(DateTimeOffset.Parse("2026-12-29T23:58:00Z"),
            DateTimeOffset.Parse(root.GetProperty("clock_server_time").GetString()!));
        Assert.Equal(60, root.GetProperty("clock_threshold_seconds").GetInt32());
        Assert.True(root.GetProperty("clock_exceeds_threshold").GetBoolean());
        Assert.Equal("ahead", root.GetProperty("clock_sync_status").GetString());
    }

    [Fact]
    public async Task LivePost_InvalidClockFields_Still200_LiveSaved()
    {
        const string badClock =
            "\"clock_offset_seconds\":99999,"
            + "\"clock_last_client_time\":\"2026-12-30T00:00:00Z\","
            + "\"clock_server_time\":\"2026-12-29T23:58:00Z\","
            + "\"clock_threshold_seconds\":60,"
            + "\"clock_exceeds_threshold\":true,"
            + "\"clock_sync_status\":\"ahead\"";
        var post = await _fixture.HttpClient.PostAsync($"/live/{_fixture.TestClientId}",
            new StringContent(LiveBodyWithClock(badClock), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, post.StatusCode);

        var get = await _fixture.HttpClient.GetAsync($"/clients/{_fixture.TestClientId}/live");
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        using var doc = JsonDocument.Parse(await get.Content.ReadAsStringAsync());
        Assert.Equal(1, doc.RootElement.GetProperty("state").GetInt32());
    }

    // ---------- HTTP: GET /clients memuat field clock ----------

    [Fact]
    public async Task GetClients_IncludesClockFields()
    {
        var post = await _fixture.HttpClient.PostAsync($"/live/{_fixture.TestClientId}",
            new StringContent(LiveBodyWithClock(ValidClockJson), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        _fixture.SqliteStorage.UpdateLastSeen(_fixture.TestClientId);

        var noneId = "clock-none-" + Guid.NewGuid().ToString("N");
        _fixture.SqliteStorage.UpdateLastSeen(noneId);

        var get = await _fixture.HttpClient.GetAsync("/clients");
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        using var doc = JsonDocument.Parse(await get.Content.ReadAsStringAsync());
        var rows = doc.RootElement.EnumerateArray().ToList();

        var row = rows.First(e => e.GetProperty("client_id").GetString() == _fixture.TestClientId);
        Assert.Equal(120.5, row.GetProperty("clock_offset_seconds").GetDouble());
        Assert.Equal(60, row.GetProperty("clock_threshold_seconds").GetInt32());
        Assert.True(row.GetProperty("clock_exceeds_threshold").GetBoolean());
        Assert.Equal("ahead", row.GetProperty("clock_sync_status").GetString());
        Assert.True(DateTimeOffset.TryParse(row.GetProperty("clock_last_client_time").GetString(), out _));
        Assert.True(DateTimeOffset.TryParse(row.GetProperty("clock_server_time").GetString(), out _));

        var noneRow = rows.First(e => e.GetProperty("client_id").GetString() == noneId);
        Assert.Equal(JsonValueKind.Null, noneRow.GetProperty("clock_offset_seconds").ValueKind);
        Assert.Equal(JsonValueKind.Null, noneRow.GetProperty("clock_last_client_time").ValueKind);
        Assert.Equal(JsonValueKind.Null, noneRow.GetProperty("clock_server_time").ValueKind);
        Assert.Equal(JsonValueKind.Null, noneRow.GetProperty("clock_threshold_seconds").ValueKind);
        Assert.Equal(JsonValueKind.Null, noneRow.GetProperty("clock_exceeds_threshold").ValueKind);
        Assert.Equal(JsonValueKind.Null, noneRow.GetProperty("clock_sync_status").ValueKind);
    }

    // ---------- GET /clients/{id}/config: clock_threshold_seconds ----------

    [Fact]
    public async Task GetConfig_DefaultClockThreshold_Is60()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"workpulse-clock-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var tokensFile = Path.Combine(dir, "tokens.json");
        File.WriteAllText(tokensFile, $"{{\"{_fixture.TestClientId}\": \"{_fixture.TestTokenHash}\"}}");
        using var storage = new SqliteStorage(Path.Combine(dir, "workpulse.db"));
        var endpoints = new LiveEndpoints(
            new TokenStore(tokensFile),
            new LiveStateStore(),
            storage,
            NullLogger<LiveEndpoints>.Instance);
        var context = new DefaultHttpContext();
        context.Request.Headers.Authorization = $"Bearer {_fixture.TestToken}";

        var (status, body) = await ExecuteAsync(endpoints.GetConfig(_fixture.TestClientId, context.Request));

        Assert.Equal(200, status);
        using var doc = JsonDocument.Parse(body);
        Assert.Equal(60, doc.RootElement.GetProperty("clock_threshold_seconds").GetInt32());
    }

    // ---------- POST /admin/clock-threshold ----------

    [Fact]
    public async Task PostClockThreshold_Valid_SetsThreshold()
    {
        var resp = await _fixture.HttpClient.PostAsync("/admin/clock-threshold",
            new StringContent("{\"threshold_seconds\":120}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        Assert.Equal(120, doc.RootElement.GetProperty("threshold_seconds").GetInt32());
        Assert.Equal("120", _fixture.SqliteStorage.GetProductivitySetting("clock.threshold_seconds"));

        var get = await _fixture.HttpClient.GetAsync($"/clients/{_fixture.TestClientId}/config");
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        using var doc2 = JsonDocument.Parse(await get.Content.ReadAsStringAsync());
        Assert.Equal(120, doc2.RootElement.GetProperty("clock_threshold_seconds").GetInt32());
    }

    [Theory]
    [InlineData("{\"threshold_seconds\":0}")]
    [InlineData("{\"threshold_seconds\":-5}")]
    [InlineData("{\"threshold_seconds\":3601}")]
    [InlineData("{\"threshold_seconds\":\"120\"}")]
    [InlineData("{}")]
    [InlineData("bukan json")]
    public async Task PostClockThreshold_Invalid_Returns400(string body)
    {
        var resp = await _fixture.HttpClient.PostAsync("/admin/clock-threshold",
            new StringContent(body, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        Assert.Equal("WP-TIME-003", doc.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task PostClockThreshold_WithoutSession_Returns401()
    {
        var resp = await _fixture.AnonymousHttpClient.PostAsync("/admin/clock-threshold",
            new StringContent("{\"threshold_seconds\":120}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
    }
}
