using System.Net;
using System.Text;
using System.Text.Json;
using WorkPulse.Server.Endpoints;
using WorkPulse.Server.Models;
using WorkPulse.Server.Storage;
using Xunit;

namespace WorkPulse.Server.Tests;

/// <summary>
/// Tes pelacakan versi agent:
/// parse agent_version di POST /live, persist di SQLite (tahan restart),
/// expose di GET /clients + endpoint baru GET /clients/agents dan
/// GET /clients/{clientId}/agent.
/// </summary>
public class AgentVersionTests : IClassFixture<TestFixture>
{
    private readonly TestFixture _fixture;

    public AgentVersionTests(TestFixture fixture)
    {
        _fixture = fixture;
    }

    private const string LiveBodyBase = "\"state\":1,\"app\":\"chrome.exe\",\"title\":\"YouTube\",\"since\":\"2026-12-25T11:18:04.391+07:00\"";

    private static string LiveBodyWithVersion(string version)
        => "{" + LiveBodyBase + ",\"agent_version\":\"" + version + "\"}";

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

    private async Task IngestOneLineAsync(string clientId, string date)
    {
        var lines = new List<ActivityLine>
        {
            new()
            {
                Start = DateTimeOffset.Parse($"{date}T04:18:25.0000000+07:00"),
                End = DateTimeOffset.Parse($"{date}T04:18:36.7030000+07:00"),
                Dur = 11,
                State = ComputerState.ActiveApp,
                App = "chrome.exe",
                Title = "Rain Sounds | YouTube"
            }
        };
        var resp = await _fixture.HttpClient.PostAsync($"/ingest/{clientId}/activity/{date}",
            new StringContent(MakeEnvelope(lines), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }

    // ---------- Parse ----------

    [Fact]
    public void TryParseLivePayload_WithAgentVersion_ParsesIt()
    {
        var ok = LiveEndpoints.TryParseLivePayload("c1", LiveBodyWithVersion("2.4.1"), out var state, out _);
        Assert.True(ok);
        Assert.Equal("2.4.1", state!.AgentVersion);
    }

    [Fact]
    public void TryParseLivePayload_WithoutAgentVersion_Null()
    {
        var ok = LiveEndpoints.TryParseLivePayload("c1", "{" + LiveBodyBase + "}", out var state, out _);
        Assert.True(ok);
        Assert.Null(state!.AgentVersion);
    }

    [Fact]
    public void TryParseLivePayload_UnknownFields_Ignored()
    {
        var body = "{" + LiveBodyBase + ",\"agent_version\":\"2.4.1\",\"field_tak_dikenal\":123,\"lainnya\":\"x\"}";
        var ok = LiveEndpoints.TryParseLivePayload("c1", body, out var state, out _);
        Assert.True(ok);
        Assert.Equal("2.4.1", state!.AgentVersion);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("123456789012345678901234567890123")] // 33 karakter > batas 32
    [InlineData("2.4.1; rm -rf /")]
    [InlineData("2.4.1/x")] // garis miring tidak aman
    [InlineData("versi 2.4.1")] // spasi tidak aman
    public void TryParseLivePayload_BadAgentVersion_IgnoredNotError(string version)
    {
        var ok = LiveEndpoints.TryParseLivePayload("c1", LiveBodyWithVersion(version), out var state, out _);
        Assert.True(ok);
        Assert.Null(state!.AgentVersion);
    }

    [Fact]
    public void TryParseLivePayload_NonStringAgentVersion_IgnoredNotError()
    {
        var body = "{" + LiveBodyBase + ",\"agent_version\":241}";
        var ok = LiveEndpoints.TryParseLivePayload("c1", body, out var state, out _);
        Assert.True(ok);
        Assert.Null(state!.AgentVersion);
    }

    [Theory]
    [InlineData("2.4.1", "2.4.1")]
    [InlineData("2.4.1-beta+build.7", "2.4.1-beta+build.7")]
    [InlineData("  2.4.1  ", "2.4.1")]
    [InlineData("12345678901234567890123456789012", "12345678901234567890123456789012")] // tepat 32
    public void SanitizeAgentVersion_AcceptsCleanValues(string input, string expected)
    {
        Assert.Equal(expected, LiveEndpoints.SanitizeAgentVersion(input));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("123456789012345678901234567890123")] // 33 karakter
    [InlineData("a/b")]
    [InlineData("a\"b")]
    [InlineData("a\tb")]
    public void SanitizeAgentVersion_RejectsUnsafeValues(string? input)
    {
        Assert.Null(LiveEndpoints.SanitizeAgentVersion(input));
    }

    // ---------- Storage ----------

    [Fact]
    public void SqliteStorage_AgentVersion_SetGet_Upsert_Unknown()
    {
        var storage = _fixture.SqliteStorage;

        Assert.Null(storage.GetAgentVersion("av-unit-client"));

        var t1 = new DateTimeOffset(2026, 12, 27, 6, 0, 0, TimeSpan.Zero);
        storage.SetAgentVersion("av-unit-client", "2.3.0", t1);
        var got = storage.GetAgentVersion("av-unit-client");
        Assert.NotNull(got);
        Assert.Equal("2.3.0", got!.Value.Version);
        Assert.Equal(t1.ToString("O"), got.Value.UpdatedAt);

        var t2 = t1.AddMinutes(5);
        storage.SetAgentVersion("av-unit-client", "2.4.1", t2);
        var got2 = storage.GetAgentVersion("av-unit-client");
        Assert.Equal("2.4.1", got2!.Value.Version);
        Assert.Equal(t2.ToString("O"), got2.Value.UpdatedAt);
    }

    [Fact]
    public void SqliteStorage_AgentVersion_SurvivesReopen()
    {
        // Bukti persist: instance baru di berkas DB yang sama membaca kembali.
        var dbPath = Path.Combine(_fixture.DataRoot, "workpulse.db");
        var t = new DateTimeOffset(2026, 12, 27, 6, 30, 0, TimeSpan.Zero);
        _fixture.SqliteStorage.SetAgentVersion("av-reopen-client", "2.4.1", t);

        using var reopened = new SqliteStorage(dbPath);
        var got = reopened.GetAgentVersion("av-reopen-client");
        Assert.NotNull(got);
        Assert.Equal("2.4.1", got!.Value.Version);
        Assert.Equal(t.ToString("O"), got.Value.UpdatedAt);
    }

    // ---------- HTTP ----------

    [Fact]
    public async Task LivePost_WithAgentVersion_PersistsAndShowsInClients()
    {
        var client = _fixture.TestClientId;
        var today = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd");
        await IngestOneLineAsync(client, today);

        var post = await _fixture.HttpClient.PostAsync($"/live/{client}",
            new StringContent(LiveBodyWithVersion("9.9.9-test"), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, post.StatusCode);

        // Persist di SQLite (bukan hanya memori).
        var stored = _fixture.SqliteStorage.GetAgentVersion(client);
        Assert.NotNull(stored);
        Assert.Equal("9.9.9-test", stored!.Value.Version);

        var get = await _fixture.HttpClient.GetAsync("/clients");
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        using var doc = JsonDocument.Parse(await get.Content.ReadAsStringAsync());
        var row = doc.RootElement.EnumerateArray().First(e => e.GetProperty("client_id").GetString() == client);
        Assert.Equal("9.9.9-test", row.GetProperty("agent_version").GetString());
        Assert.False(string.IsNullOrWhiteSpace(row.GetProperty("agent_version_updated_at").GetString()));
    }

    [Fact]
    public async Task LivePost_LegacyPayloadWithoutVersion_Returns200()
    {
        var post = await _fixture.HttpClient.PostAsync($"/live/{_fixture.TestClientId}",
            new StringContent("{" + LiveBodyBase + "}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
    }

    [Fact]
    public async Task LivePost_WithUnknownField_Returns200()
    {
        var body = "{" + LiveBodyBase + ",\"agent_version\":\"2.4.1\",\"field_baru\":true}";
        var post = await _fixture.HttpClient.PostAsync($"/live/{_fixture.TestClientId}",
            new StringContent(body, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
    }

    [Fact]
    public async Task LivePost_InvalidState_Still400()
    {
        var body = "{\"state\":99,\"app\":\"a\",\"title\":\"t\",\"since\":\"2026-12-25T11:18:04+07:00\"}";
        var post = await _fixture.HttpClient.PostAsync($"/live/{_fixture.TestClientId}",
            new StringContent(body, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, post.StatusCode);
    }

    [Fact]
    public async Task GetAgents_List_HasFreshClient()
    {
        var client = _fixture.TestClientId;
        var today = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd");
        await IngestOneLineAsync(client, today);

        var post = await _fixture.HttpClient.PostAsync($"/live/{client}",
            new StringContent(LiveBodyWithVersion("7.7.7"), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, post.StatusCode);

        var get = await _fixture.HttpClient.GetAsync("/clients/agents");
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        using var doc = JsonDocument.Parse(await get.Content.ReadAsStringAsync());
        var row = doc.RootElement.EnumerateArray().First(e => e.GetProperty("client_id").GetString() == client);
        Assert.Equal("7.7.7", row.GetProperty("agent_version").GetString());
        Assert.False(string.IsNullOrWhiteSpace(row.GetProperty("agent_version_updated_at").GetString()));
        Assert.Equal("Berjalan", row.GetProperty("service_status").GetString());
        Assert.Equal("lengkap", row.GetProperty("data_gap").GetString());
        Assert.True(row.GetProperty("enrolled").GetBoolean());
        Assert.Equal("online", row.GetProperty("status").GetString());
        Assert.False(string.IsNullOrWhiteSpace(row.GetProperty("last_seen").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(row.GetProperty("last_data_at").GetString()));
    }

    [Fact]
    public async Task GetAgent_Single_ReturnsRow_UnknownReturns404()
    {
        var client = _fixture.TestClientId;
        var post = await _fixture.HttpClient.PostAsync($"/live/{client}",
            new StringContent(LiveBodyWithVersion("8.8.8"), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, post.StatusCode);

        var get = await _fixture.HttpClient.GetAsync($"/clients/{client}/agent");
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        using var doc = JsonDocument.Parse(await get.Content.ReadAsStringAsync());
        Assert.Equal(client, doc.RootElement.GetProperty("client_id").GetString());
        Assert.Equal("8.8.8", doc.RootElement.GetProperty("agent_version").GetString());
        Assert.Equal("Berjalan", doc.RootElement.GetProperty("service_status").GetString());
        Assert.True(doc.RootElement.GetProperty("enrolled").GetBoolean());

        var missing = await _fixture.HttpClient.GetAsync("/clients/tidak-ada-client/agent");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task GetAgents_DiscoveredNotEnrolled_FallsBackToDiscoveryVersion()
    {
        _fixture.SqliteStorage.UpsertDiscovered("disc-agent-1", "PC-BARU-01", "10.0.0.50", "2.3.0");

        var get = await _fixture.HttpClient.GetAsync("/clients/agents");
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        using var doc = JsonDocument.Parse(await get.Content.ReadAsStringAsync());
        var row = doc.RootElement.EnumerateArray().First(e => e.GetProperty("client_id").GetString() == "disc-agent-1");
        Assert.Equal("2.3.0", row.GetProperty("agent_version").GetString());
        Assert.False(row.GetProperty("enrolled").GetBoolean());
        Assert.Equal("tidak diketahui", row.GetProperty("service_status").GetString());
        Assert.Equal("tidak diketahui", row.GetProperty("data_gap").GetString());
        Assert.Null(row.GetProperty("last_data_at").GetString());
        Assert.Equal("not_enrolled", row.GetProperty("status").GetString());
    }

    // ---------- BuildAgentRow (murni, deterministik) ----------

    private static WorkPulse.Server.Services.ClientHealthSignals Signals(
        DateTimeOffset? live, DateTimeOffset? upload, DateTimeOffset? discovery, bool enrolled)
        => new(live, upload, discovery, enrolled);

    [Fact]
    public void BuildAgentRow_UploadOnly_NoVersion_UnknownVersion_Lengkap()
    {
        var now = new DateTimeOffset(2026, 12, 27, 13, 0, 0, TimeSpan.Zero);
        var upload = now.AddSeconds(-30);

        var row = ReadEndpoints.BuildAgentRow(
            "c1", Signals(null, upload, null, true),
            null, null, null, null, null, null, now);

        Assert.Equal("tidak diketahui", row.AgentVersion);
        Assert.Null(row.AgentVersionUpdatedAt);
        Assert.Equal("Berjalan", row.ServiceStatus);
        Assert.Equal("lengkap", row.DataGap);
        Assert.Equal(upload.ToString("O"), row.LastDataAt);
        Assert.Equal(upload.ToString("O"), row.LastSeen);
        Assert.True(row.Enrolled);
    }

    [Fact]
    public void BuildAgentRow_StaleUpload_GapAndUnknownService()
    {
        var now = new DateTimeOffset(2026, 12, 27, 13, 0, 0, TimeSpan.Zero);
        var upload = now.AddHours(-1);

        var row = ReadEndpoints.BuildAgentRow(
            "c1", Signals(null, upload, null, true),
            "2.4.1", now.AddHours(-1).ToString("O"), null, null, null, null, now);

        Assert.Equal("2.4.1", row.AgentVersion);
        Assert.Equal("tidak diketahui", row.ServiceStatus);
        Assert.Equal("ada jeda", row.DataGap);
    }

    [Fact]
    public void BuildAgentRow_NoSignals_AllUnknown()
    {
        var now = new DateTimeOffset(2026, 12, 27, 13, 0, 0, TimeSpan.Zero);

        var row = ReadEndpoints.BuildAgentRow(
            "c1", Signals(null, null, null, true),
            null, null, null, null, null, null, now);

        Assert.Equal("tidak diketahui", row.AgentVersion);
        Assert.Equal("tidak diketahui", row.ServiceStatus);
        Assert.Equal("tidak diketahui", row.DataGap);
        Assert.Null(row.LastSeen);
        Assert.Null(row.LastDataAt);
    }

    [Fact]
    public void BuildAgentRow_DiscoveryVersion_FallbackWhenNoStoredVersion()
    {
        var now = new DateTimeOffset(2026, 12, 27, 13, 0, 0, TimeSpan.Zero);
        var discovery = now.AddSeconds(-20);

        var row = ReadEndpoints.BuildAgentRow(
            "c1", Signals(null, null, discovery, false),
            null, null, "2.3.0", null, "PC-BARU-01", "10.0.0.50", now);

        Assert.Equal("2.3.0", row.AgentVersion);
        Assert.Equal(discovery.ToString("O"), row.AgentVersionUpdatedAt);
        Assert.False(row.Enrolled);
        Assert.Equal("tidak diketahui", row.ServiceStatus);
        Assert.Equal("tidak diketahui", row.DataGap);
    }

    [Fact]
    public void BuildAgentRow_StoredVersion_BeatsDiscoveryVersion()
    {
        var now = new DateTimeOffset(2026, 12, 27, 13, 0, 0, TimeSpan.Zero);
        var live = now.AddSeconds(-2);

        var row = ReadEndpoints.BuildAgentRow(
            "c1", Signals(live, null, null, true),
            "2.4.1", now.AddSeconds(-2).ToString("O"), "2.3.0", null, null, null, now);

        Assert.Equal("2.4.1", row.AgentVersion);
        Assert.Equal("Berjalan", row.ServiceStatus);
    }
}
