using System.Net;
using System.Text;
using System.Text.Json;
using WorkPulse.Server.Endpoints;
using WorkPulse.Server.Services;
using Xunit;

namespace WorkPulse.Server.Tests;

/// <summary>
/// Tes live-state + config interval live. Tes HTTP memakai TestFixture
/// (aplikasi nyata di 127.0.0.1:0, satu fixture per class — perubahan config
/// di tes alur tidak bocor ke class lain).
/// </summary>
public class LiveTests : IClassFixture<TestFixture>
{
    private readonly TestFixture _fixture;

    public LiveTests(TestFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public void LiveIntervalConfig_Resolve_Precedence()
    {
        Assert.Equal(2000, LiveIntervalConfig.Resolve(null, null));
        Assert.Equal(3000, LiveIntervalConfig.Resolve(null, 3000));
        Assert.Equal(5000, LiveIntervalConfig.Resolve(5000, 3000));
    }

    [Theory]
    [InlineData(499, false)]
    [InlineData(500, true)]
    [InlineData(2000, true)]
    [InlineData(60000, true)]
    [InlineData(60001, false)]
    public void LiveIntervalConfig_IsValid_Boundaries(int ms, bool expected)
    {
        Assert.Equal(expected, LiveIntervalConfig.IsValid(ms));
    }

    [Fact]
    public void LiveStateStore_SetGet_Overwrite_Missing()
    {
        var store = new LiveStateStore();
        Assert.False(store.TryGet("c1", out _));

        var first = new Models.LiveState
        {
            ClientId = "c1",
            State = 2,
            App = "chrome.exe",
            Title = "A",
            Since = DateTimeOffset.UtcNow.AddMinutes(-5),
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        store.Set(first);
        Assert.True(store.TryGet("c1", out var got));
        Assert.Equal("A", got!.Title);

        var second = first with { Title = "B" };
        store.Set(second);
        Assert.True(store.TryGet("c1", out var got2));
        Assert.Equal("B", got2!.Title);
    }

    [Fact]
    public void SqliteStorage_LiveConfig_SetGet_Upsert()
    {
        var storage = _fixture.SqliteStorage;

        Assert.Null(storage.GetLiveIntervalMs("cfg-unit-client"));

        storage.SetLiveIntervalMs("cfg-unit-client", 5000);
        Assert.Equal(5000, storage.GetLiveIntervalMs("cfg-unit-client"));

        storage.SetLiveIntervalMs("cfg-unit-client", 7000);
        Assert.Equal(7000, storage.GetLiveIntervalMs("cfg-unit-client"));

        // Override client menang atas global (Resolve) — tanpa bergantung pada
        // isi global di DB bersama (tes alur config bisa sudah mengisinya).
        Assert.Equal(7000, LiveIntervalConfig.Resolve(
            storage.GetLiveIntervalMs("cfg-unit-client"), 3000));
    }

    [Theory]
    [InlineData("{\"state\":9,\"app\":\"a\",\"title\":\"t\",\"since\":\"2026-12-25T11:18:04+07:00\"}", false)]
    [InlineData("{\"app\":\"a\",\"title\":\"t\",\"since\":\"2026-12-25T11:18:04+07:00\"}", false)]
    [InlineData("{\"state\":2,\"app\":\"a\",\"title\":\"t\",\"since\":\"bukan-tanggal\"}", false)]
    [InlineData("{\"state\":2,\"app\":\"a\",\"title\":\"t\",\"since\":\"2026-12-25T11:18:04+07:00\"}", true)]
    [InlineData("bukan json", false)]
    public void TryParseLivePayload_Validation(string body, bool expected)
    {
        var ok = LiveEndpoints.TryParseLivePayload("c1", body, out var state, out _);
        Assert.Equal(expected, ok);
        if (expected)
        {
            Assert.Equal(2, state!.State);
            Assert.Equal("a", state.App);
        }
    }

    [Theory]
    [InlineData("{\"live_interval_ms\":2000}", true)]
    [InlineData("{\"live_interval_ms\":499}", false)]
    [InlineData("{\"live_interval_ms\":60001}", false)]
    [InlineData("{}", false)]
    [InlineData("bukan json", false)]
    public void TryParseConfigInterval_Validation(string body, bool expected)
    {
        var ok = LiveEndpoints.TryParseConfigInterval(body, out var ms, out _);
        Assert.Equal(expected, ok);
        if (expected)
        {
            Assert.Equal(2000, ms);
        }
    }

    [Fact]
    public async Task LivePost_ThenGetLive_ReturnsState()
    {
        var body = "{\"state\":1,\"app\":\"chrome.exe\",\"title\":\"YouTube\",\"since\":\"2026-12-25T11:18:04.391+07:00\"}";
        var post = await _fixture.HttpClient.PostAsync($"/live/{_fixture.TestClientId}",
            new StringContent(body, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, post.StatusCode);

        var get = await _fixture.HttpClient.GetAsync($"/clients/{_fixture.TestClientId}/live");
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        var json = await get.Content.ReadAsStringAsync();
        Assert.Contains("\"state\":1", json);
        Assert.Contains("chrome.exe", json);
        Assert.Contains("YouTube", json);
        Assert.Contains("updated_at", json);
        Assert.Contains("2026-12-25", json);
    }

    [Fact]
    public async Task LivePost_WithoutAuth_Returns401()
    {
        var body = "{\"state\":2,\"app\":\"a\",\"title\":\"t\",\"since\":\"2026-12-25T11:18:04+07:00\"}";
        var post = await _fixture.AnonymousHttpClient.PostAsync($"/live/{_fixture.TestClientId}",
            new StringContent(body, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, post.StatusCode);
    }

    [Fact]
    public async Task LivePost_InvalidState_Returns400()
    {
        var body = "{\"state\":9,\"app\":\"a\",\"title\":\"t\",\"since\":\"2026-12-25T11:18:04+07:00\"}";
        var post = await _fixture.HttpClient.PostAsync($"/live/{_fixture.TestClientId}",
            new StringContent(body, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, post.StatusCode);
    }

    [Fact]
    public async Task GetLive_UnknownClient_Returns404()
    {
        var get = await _fixture.HttpClient.GetAsync("/clients/no-such-client/live");
        Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);
    }

    [Fact]
    public async Task GetConfig_WithoutAuth_Returns401()
    {
        var get = await _fixture.AnonymousHttpClient.GetAsync($"/clients/{_fixture.TestClientId}/config");
        Assert.Equal(HttpStatusCode.Unauthorized, get.StatusCode);
    }

    [Fact]
    public async Task Config_Flow_Default_ThenClientOverride_ThenGlobal()
    {
        var client = _fixture.TestClientId;

        // 1. Default: 2000, source "default".
        var get0 = await _fixture.HttpClient.GetAsync($"/clients/{client}/config");
        Assert.Equal(HttpStatusCode.OK, get0.StatusCode);
        using (var doc = JsonDocument.Parse(await get0.Content.ReadAsStringAsync()))
        {
            Assert.Equal(2000, doc.RootElement.GetProperty("live_interval_ms").GetInt32());
            Assert.Equal("default", doc.RootElement.GetProperty("source").GetString());
        }

        // 2. Override per client 5000 (butuh cookie sesi admin sejak item 5/login;
        //    tanpa cookie, POST /clients/{id}/config menjawab 401 — lihat AuthTests).
        var setClient = await _fixture.HttpClient.PostAsync($"/clients/{client}/config",
            new StringContent("{\"live_interval_ms\":5000}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, setClient.StatusCode);
        using (var doc = JsonDocument.Parse(await setClient.Content.ReadAsStringAsync()))
        {
            Assert.Equal(5000, doc.RootElement.GetProperty("live_interval_ms").GetInt32());
            Assert.Equal("client", doc.RootElement.GetProperty("scope").GetString());
        }

        var get1 = await _fixture.HttpClient.GetAsync($"/clients/{client}/config");
        using (var doc = JsonDocument.Parse(await get1.Content.ReadAsStringAsync()))
        {
            Assert.Equal(5000, doc.RootElement.GetProperty("live_interval_ms").GetInt32());
            Assert.Equal("client", doc.RootElement.GetProperty("source").GetString());
        }

        // 3. Nilai di luar batas ditolak 400; interval lama dipertahankan.
        var setBad = await _fixture.HttpClient.PostAsync($"/clients/{client}/config",
            new StringContent("{\"live_interval_ms\":100}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, setBad.StatusCode);
        var get2 = await _fixture.HttpClient.GetAsync($"/clients/{client}/config");
        using (var doc = JsonDocument.Parse(await get2.Content.ReadAsStringAsync()))
        {
            Assert.Equal(5000, doc.RootElement.GetProperty("live_interval_ms").GetInt32());
        }

        // 4. Default global 3000 via POST /config; override client tetap menang.
        var setGlobal = await _fixture.HttpClient.PostAsync("/config",
            new StringContent("{\"live_interval_ms\":3000}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, setGlobal.StatusCode);
        using (var doc = JsonDocument.Parse(await setGlobal.Content.ReadAsStringAsync()))
        {
            Assert.Equal("global", doc.RootElement.GetProperty("scope").GetString());
        }

        var get3 = await _fixture.HttpClient.GetAsync($"/clients/{client}/config");
        using (var doc = JsonDocument.Parse(await get3.Content.ReadAsStringAsync()))
        {
            Assert.Equal(5000, doc.RootElement.GetProperty("live_interval_ms").GetInt32());
        }

        // Global tersimpan di SQLite (bertahan lewat restart).
        Assert.Equal(3000, _fixture.SqliteStorage.GetLiveIntervalMs(LiveIntervalConfig.GlobalKey));

        // 5. POST /config dengan client_id = override per client lewat jalur global.
        var setViaGlobal = await _fixture.HttpClient.PostAsync("/config",
            new StringContent($"{{\"client_id\":\"{client}\",\"live_interval_ms\":7000}}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, setViaGlobal.StatusCode);
        var get4 = await _fixture.HttpClient.GetAsync($"/clients/{client}/config");
        using (var doc = JsonDocument.Parse(await get4.Content.ReadAsStringAsync()))
        {
            Assert.Equal(7000, doc.RootElement.GetProperty("live_interval_ms").GetInt32());
        }
    }
}
