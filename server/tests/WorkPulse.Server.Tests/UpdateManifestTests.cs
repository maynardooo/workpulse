using System.Net;
using System.Text;
using System.Text.Json;
using WorkPulse.Server.Services;
using Xunit;

namespace WorkPulse.Server.Tests;

/// <summary>
/// Tes Fase 3.3 (server) — manifest + paket update Agent (WP-UPD-007):
/// GET /client/updates/manifest, GET /client/updates/package/{version},
/// POST /admin/updates/reload, dan field `update` di GET /clients/{id}/config.
/// Tes yang mengubah ./data/updates/ memakai fixture INLINE sendiri (bukan
/// fixture class): manifest/paket yang ditulis tidak boleh mengganggu tes lain.
/// </summary>
public class UpdateManifestTests : IClassFixture<TestFixture>
{
    private readonly TestFixture _fixture;

    public UpdateManifestTests(TestFixture fixture)
    {
        _fixture = fixture;
    }

    private static async Task<TestFixture> NewFixtureAsync()
    {
        var fixture = new TestFixture();
        await fixture.InitializeAsync();
        return fixture;
    }

    private const string TestSha256 = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private static string ValidManifestJson(string version = "1.0.40", string? sha256 = null)
    {
        return "{\"version\":\"" + version + "\","
            + "\"published_at\":\"2026-12-28T10:00:00+07:00\","
            + "\"agent\":{\"version\":\"" + version + "\","
            + "\"url\":\"/client/updates/package/" + version + "\","
            + "\"sha256\":\"" + (sha256 ?? TestSha256) + "\","
            + "\"size_bytes\":48},"
            + "\"service\":{\"version\":\"" + version + "\",\"requires_msi\":true},"
            + "\"min_service_version\":\"1.0.39\"}";
    }

    // Manifest minimal untuk tes aturan min_service_version (WP-UPD-005):
    // agent.version boleh dihilangkan (bila tidak ada, versi Agent yang
    // ditawarkan = versi manifest), begitu pula min_service_version.
    private static string ManifestJsonWithMin(string version, string? agentVersion, string? minServiceVersion)
    {
        var agentVersionPart = agentVersion is null
            ? string.Empty
            : ",\"version\":\"" + agentVersion + "\"";
        var minPart = minServiceVersion is null
            ? string.Empty
            : ",\"min_service_version\":\"" + minServiceVersion + "\"";
        return "{\"version\":\"" + version + "\","
            + "\"agent\":{\"url\":\"/client/updates/package/" + version + "\","
            + "\"sha256\":\"" + TestSha256 + "\""
            + agentVersionPart + "}"
            + minPart + "}";
    }

    private static void WriteManifest(TestFixture fixture, string json)
    {
        var dir = Path.Combine(fixture.DataRoot, "updates");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "manifest.json"), json);
    }

    private static void WritePackage(TestFixture fixture, string version, byte[] bytes)
    {
        var dir = Path.Combine(fixture.DataRoot, "updates", version);
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "WorkPulseAgent.zip"), bytes);
    }

    private static async Task ReloadAsync(HttpClient admin)
    {
        var resp = await admin.PostAsync("/admin/updates/reload", null);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }

    private static StringContent LiveBodyWithVersion(string version)
    {
        var body = "{\"state\":2,\"app\":\"chrome.exe\",\"title\":\"Tes\","
            + "\"since\":\"2026-12-25T11:18:04.391+07:00\","
            + "\"agent_version\":\"" + version + "\"}";
        return new StringContent(body, Encoding.UTF8, "application/json");
    }

    private static async Task<JsonDocument> GetConfigAsync(HttpClient bearer, string clientId)
    {
        var resp = await bearer.GetAsync($"/clients/{clientId}/config");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        return JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Manifest_Valid_ReloadThenGet_ReturnsManifest()
    {
        var fixture = await NewFixtureAsync();
        try
        {
            WriteManifest(fixture, ValidManifestJson());

            // Fixture.HttpClient membawa cookie admin + CSRF (untuk reload)
            // sekaligus Bearer client (untuk GET manifest).
            await ReloadAsync(fixture.HttpClient);

            var resp = await fixture.HttpClient.GetAsync("/client/updates/manifest");
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.Equal("1.0.40", doc.RootElement.GetProperty("version").GetString());
            Assert.Equal(TestSha256, doc.RootElement.GetProperty("agent").GetProperty("sha256").GetString());
            Assert.Equal("/client/updates/package/1.0.40", doc.RootElement.GetProperty("agent").GetProperty("url").GetString());
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task Manifest_Missing_GetReturns404()
    {
        var fixture = await NewFixtureAsync();
        try
        {
            var resp = await fixture.HttpClient.GetAsync("/client/updates/manifest");
            Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task Manifest_Corrupt_ReloadReturns500_WpUpd007()
    {
        var fixture = await NewFixtureAsync();
        try
        {
            WriteManifest(fixture, "{bukan json yang valid");

            var reload = await fixture.HttpClient.PostAsync("/admin/updates/reload", null);
            Assert.Equal(HttpStatusCode.InternalServerError, reload.StatusCode);
            Assert.Contains("WP-UPD-007", await reload.Content.ReadAsStringAsync());

            // Manifest korup juga dijawab 500 WP-UPD-007 di GET.
            var get = await fixture.HttpClient.GetAsync("/client/updates/manifest");
            Assert.Equal(HttpStatusCode.InternalServerError, get.StatusCode);
            Assert.Contains("WP-UPD-007", await get.Content.ReadAsStringAsync());
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task Manifest_InvalidSchema_ReloadReturns500_WpUpd007()
    {
        var fixture = await NewFixtureAsync();
        try
        {
            // JSON valid tapi sha256 bukan 64-hex → skema tidak valid.
            WriteManifest(fixture, ValidManifestJson(sha256: "bukan-hash"));

            var reload = await fixture.HttpClient.PostAsync("/admin/updates/reload", null);
            Assert.Equal(HttpStatusCode.InternalServerError, reload.StatusCode);
            Assert.Contains("WP-UPD-007", await reload.Content.ReadAsStringAsync());
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task Package_WithoutBearer_Returns401()
    {
        using var anon = new HttpClient { BaseAddress = _fixture.AnonymousHttpClient.BaseAddress };
        var resp = await anon.GetAsync("/client/updates/package/1.0.40");
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        Assert.Contains("WP-UPL-001", await resp.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Package_UnknownVersion_Returns404()
    {
        var fixture = await NewFixtureAsync();
        try
        {
            var resp = await fixture.HttpClient.GetAsync("/client/updates/package/9.9.9");
            Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task Package_TraversalVersion_Returns404()
    {
        var fixture = await NewFixtureAsync();
        try
        {
            // ".." di-encode: harus ditolak (bukan menyajikan file di luar
            // ./data/updates/). HttpClient meng-encode %2E%2E; server
            // menjawab 404 karena GetPackagePath menolak karakter itu.
            var resp = await fixture.HttpClient.GetAsync("/client/updates/package/%2E%2E%2Ftokens");
            Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task Package_Valid_StreamsZip_WithContentLength()
    {
        var fixture = await NewFixtureAsync();
        try
        {
            var bytes = Encoding.UTF8.GetBytes("PK-fake-zip-untuk-tes");
            WritePackage(fixture, "1.0.40", bytes);

            var resp = await fixture.HttpClient.GetAsync("/client/updates/package/1.0.40");
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.Equal("application/zip", resp.Content.Headers.ContentType?.MediaType);
            Assert.Equal(bytes.Length, resp.Content.Headers.ContentLength);
            Assert.Equal(bytes, await resp.Content.ReadAsByteArrayAsync());
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task GetConfig_OldVersion_IncludesUpdate()
    {
        var fixture = await NewFixtureAsync();
        try
        {
            WriteManifest(fixture, ValidManifestJson());
            await ReloadAsync(fixture.HttpClient);

            var live = await fixture.HttpClient.PostAsync(
                $"/live/{fixture.TestClientId}", LiveBodyWithVersion("1.0.39"));
            Assert.Equal(HttpStatusCode.OK, live.StatusCode);

            using var config = await GetConfigAsync(fixture.HttpClient, fixture.TestClientId);
            var update = config.RootElement.GetProperty("update");
            Assert.True(update.GetProperty("available").GetBoolean());
            Assert.Equal("1.0.40", update.GetProperty("version").GetString());
            Assert.Equal(TestSha256, update.GetProperty("sha256").GetString());
            Assert.Equal("/client/updates/package/1.0.40", update.GetProperty("url").GetString());
            // min_service_version + size_bytes WAJIB ikut (ValidManifestJson
            // membawa keduanya): tanpa ini cek WP-UPD-005 dan batas unduhan
            // di client tidak pernah aktif.
            Assert.Equal("1.0.39", update.GetProperty("min_service_version").GetString());
            Assert.Equal(48, update.GetProperty("size_bytes").GetInt64());
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task GetConfig_CurrentVersion_OmitsUpdate_AndAgentsRowFalse()
    {
        var fixture = await NewFixtureAsync();
        try
        {
            WriteManifest(fixture, ValidManifestJson());
            await ReloadAsync(fixture.HttpClient);

            var live = await fixture.HttpClient.PostAsync(
                $"/live/{fixture.TestClientId}", LiveBodyWithVersion("1.0.40"));
            Assert.Equal(HttpStatusCode.OK, live.StatusCode);

            using var config = await GetConfigAsync(fixture.HttpClient, fixture.TestClientId);
            Assert.False(config.RootElement.TryGetProperty("update", out _));

            // Baris PC & Agent: versi sudah terbaru → update_available false.
            var agents = await fixture.HttpClient.GetAsync("/clients/agents");
            Assert.Equal(HttpStatusCode.OK, agents.StatusCode);
            using var doc = JsonDocument.Parse(await agents.Content.ReadAsStringAsync());
            var row = doc.RootElement.EnumerateArray()
                .First(e => e.GetProperty("client_id").GetString() == fixture.TestClientId);
            Assert.False(row.GetProperty("update_available").GetBoolean());
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task GetConfig_NoStoredVersion_IncludesUpdate_AndAgentsRowTrue()
    {
        var fixture = await NewFixtureAsync();
        try
        {
            WriteManifest(fixture, ValidManifestJson());
            await ReloadAsync(fixture.HttpClient);

            // Tanpa /live sama sekali: tidak ada versi tersimpan → config
            // tetap membawa info update bila manifest ada.
            using var config = await GetConfigAsync(fixture.HttpClient, fixture.TestClientId);
            Assert.True(config.RootElement.GetProperty("update").GetProperty("available").GetBoolean());

            // Baris PC & Agent dengan versi lama → update_available true.
            var live = await fixture.HttpClient.PostAsync(
                $"/live/{fixture.TestClientId}", LiveBodyWithVersion("1.0.39"));
            Assert.Equal(HttpStatusCode.OK, live.StatusCode);
            var agents = await fixture.HttpClient.GetAsync("/clients/agents");
            Assert.Equal(HttpStatusCode.OK, agents.StatusCode);
            using var doc = JsonDocument.Parse(await agents.Content.ReadAsStringAsync());
            var row = doc.RootElement.EnumerateArray()
                .First(e => e.GetProperty("client_id").GetString() == fixture.TestClientId);
            Assert.True(row.GetProperty("update_available").GetBoolean());
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task Reload_WithoutSession_Returns401()
    {
        using var anon = new HttpClient { BaseAddress = _fixture.AnonymousHttpClient.BaseAddress };
        var resp = await anon.PostAsync("/admin/updates/reload", null);
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
    }

    [Fact]
    public async Task Reload_WithSession_WithoutCsrf_Returns403()
    {
        var (cookie, _) = await Phase2TestHelpers.LoginAsync(
            _fixture.AnonymousHttpClient, _fixture.TestAdminPassword);
        using var admin = Phase2TestHelpers.AuthedClient(
            _fixture.AnonymousHttpClient.BaseAddress, cookie, csrfToken: null);
        var resp = await admin.PostAsync("/admin/updates/reload", null);
        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
    }

    // Aturan WP-UPD-005 (blocker 6, rilis v1.0.0): min_service_version
    // tidak boleh di atas versi Agent yang ditawarkan — bila tidak, client
    // Service 1.0.0 menolak update selamanya (ServiceVersion < minService).
    // Versi Agent yang ditawarkan = agent.version bila ada, bila tidak
    // versi manifest. Validasi ini jalan di Parse, sehingga Muat ulang
    // manifest (POST /admin/updates/reload) menolaknya dengan 500 WP-UPD-007.

    [Fact]
    public void Parse_MinServiceVersionAboveAgentVersion_Throws()
    {
        // Kasus persis WP-UPD-005: Agent 1.0.0 ditawarkan dengan
        // min_service_version 1.0.39 (manifest pra-rilis).
        var ex = Assert.Throws<InvalidDataException>(() =>
            UpdateManifestStore.Parse(ManifestJsonWithMin("1.0.0", "1.0.0", "1.0.39")));
        Assert.Contains("min_service_version", ex.Message);
    }

    [Fact]
    public void Parse_MinServiceVersionEqualAgentVersion_Ok()
    {
        // Manifest rilis 1.0.0 yang sudah di-reset: min == Agent.
        var manifest = UpdateManifestStore.Parse(ManifestJsonWithMin("1.0.0", "1.0.0", "1.0.0"));
        Assert.Equal("1.0.0", manifest.MinServiceVersion);
        Assert.Equal("1.0.0", manifest.Agent.Version);
    }

    [Fact]
    public void Parse_MinServiceVersionBelowAgentVersion_Ok()
    {
        var manifest = UpdateManifestStore.Parse(ManifestJsonWithMin("1.0.40", "1.0.40", "1.0.39"));
        Assert.Equal("1.0.39", manifest.MinServiceVersion);
    }

    [Fact]
    public void Parse_MinServiceVersionAboveAgentVersion_WhenAgentVersionDiffers_Throws()
    {
        // min_service_version == versi manifest TAPI di atas agent.version:
        // yang dibandingkan adalah versi Agent yang ditawarkan, bukan
        // versi manifest.
        Assert.Throws<InvalidDataException>(() =>
            UpdateManifestStore.Parse(ManifestJsonWithMin("1.0.1", "1.0.0", "1.0.1")));
    }

    [Fact]
    public void Parse_MinServiceVersionAboveManifestVersion_WhenAgentVersionAbsent_Throws()
    {
        // Tanpa agent.version, versi Agent yang ditawarkan = versi manifest.
        Assert.Throws<InvalidDataException>(() =>
            UpdateManifestStore.Parse(ManifestJsonWithMin("1.0.0", null, "1.0.1")));
    }

    [Fact]
    public void Parse_MinServiceVersionAbsent_Ok()
    {
        var manifest = UpdateManifestStore.Parse(ManifestJsonWithMin("1.0.0", "1.0.0", null));
        Assert.Null(manifest.MinServiceVersion);
    }

    [Fact]
    public async Task Manifest_MinServiceVersionAboveAgentVersion_ReloadReturns500_WpUpd007()
    {
        var fixture = await NewFixtureAsync();
        try
        {
            WriteManifest(fixture, ManifestJsonWithMin("1.0.0", "1.0.0", "1.0.39"));

            var reload = await fixture.HttpClient.PostAsync("/admin/updates/reload", null);
            Assert.Equal(HttpStatusCode.InternalServerError, reload.StatusCode);
            Assert.Contains("WP-UPD-007", await reload.Content.ReadAsStringAsync());

            var get = await fixture.HttpClient.GetAsync("/client/updates/manifest");
            Assert.Equal(HttpStatusCode.InternalServerError, get.StatusCode);
            Assert.Contains("WP-UPD-007", await get.Content.ReadAsStringAsync());
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }
}
