using System.Net;
using System.Net.Http.Json;
using System.Text;
using WorkPulse.Server.Auth;
using Xunit;

namespace WorkPulse.Server.Tests;

/// <summary>
/// Tes Fase 2.1 — auth fail-open (S-2/S-3, WP-AUTH-007/008/010):
/// - GET path apa pun berakhiran /config TIDAK lagi lolos tanpa sesi;
///   hanya GET /clients/{id}/config persis yang dibebaskan (Bearer client).
/// - POST /config dan POST /clients/{id}/config wajib sesi admin + CSRF
///   (keputusan WP-AUTH-007: admin+CSRF, sesuai middleware).
/// - POST /config dengan client_id arbitrer (tidak terdaftar) ditolak 400.
/// Class TERPISAH dengan fixture sendiri supaya tidak mengganggu tes lain.
///
/// Perangkap HttpClient: client default menyimpan cookie Set-Cookie dari
/// login di handler-nya — tes "tanpa login" HARUS memakai client baru,
/// bukan AnonymousHttpClient fixture yang pernah dipakai login
/// (Phase2TestHelpers.LoginAsync sudah memakai client baru di dalamnya).
/// </summary>
public class Phase2AuthTests : IClassFixture<TestFixture>
{
    private readonly TestFixture _fixture;

    public Phase2AuthTests(TestFixture fixture)
    {
        _fixture = fixture;
    }

    /// <summary>Client anonim BARU (tanpa cookie tersimpan apa pun).</summary>
    private HttpClient FreshAnon()
    {
        return new HttpClient { BaseAddress = _fixture.AnonymousHttpClient.BaseAddress };
    }

    [Fact]
    public async Task Get_XConfig_WithoutLogin_Returns401()
    {
        // S-2: dulu GET /x/config lolos middleware (EndsWith "/config").
        using var client = Phase2TestHelpers.NoRedirectClient(_fixture.AnonymousHttpClient.BaseAddress);
        var resp = await client.GetAsync("/x/config");
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        Assert.Contains("WP-AUTH-008", await resp.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Get_Config_WithoutLogin_Returns401()
    {
        using var client = Phase2TestHelpers.NoRedirectClient(_fixture.AnonymousHttpClient.BaseAddress);
        var resp = await client.GetAsync("/config");
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
    }

    [Fact]
    public async Task Get_ClientConfig_WithBearer_WithoutAdminCookie_StillWorks()
    {
        // Jalur sah (Agent): GET /clients/{id}/config dengan Bearer tetap 200.
        using var client = new HttpClient { BaseAddress = _fixture.AnonymousHttpClient.BaseAddress };
        client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _fixture.TestToken);
        var resp = await client.GetAsync($"/clients/{_fixture.TestClientId}/config");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }

    [Fact]
    public async Task Get_ClientConfig_WithoutBearer_Returns401()
    {
        using var anon = FreshAnon();
        var resp = await anon.GetAsync($"/clients/{_fixture.TestClientId}/config");
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
    }

    [Fact]
    public async Task Post_Config_WithoutLogin_Returns401()
    {
        using var anon = FreshAnon();
        var resp = await anon.PostAsJsonAsync(
            "/config", new { live_interval_ms = 2000 });
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
    }

    [Fact]
    public async Task Post_Config_WithSession_WithoutCsrf_Returns403()
    {
        var (cookie, _) = await Phase2TestHelpers.LoginAsync(
            _fixture.AnonymousHttpClient, _fixture.TestAdminPassword);
        using var client = Phase2TestHelpers.AuthedClient(
            _fixture.AnonymousHttpClient.BaseAddress, cookie, csrfToken: null);
        var resp = await client.PostAsJsonAsync("/config", new { live_interval_ms = 2000 });
        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        Assert.Contains("WP-AUTH-003", await resp.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Post_Config_WithUnknownClientId_Returns400()
    {
        // S-3: client_id arbitrer ditolak (WP-AUTH-010).
        var (cookie, csrf) = await Phase2TestHelpers.LoginAsync(
            _fixture.AnonymousHttpClient, _fixture.TestAdminPassword);
        using var client = Phase2TestHelpers.AuthedClient(
            _fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);
        var resp = await client.PostAsJsonAsync("/config",
            new { client_id = "client-tidak-ada", live_interval_ms = 2000 });
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.Contains("WP-AUTH-010", await resp.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Post_ClientConfig_WithUnknownClientId_Returns400()
    {
        var (cookie, csrf) = await Phase2TestHelpers.LoginAsync(
            _fixture.AnonymousHttpClient, _fixture.TestAdminPassword);
        using var client = Phase2TestHelpers.AuthedClient(
            _fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);
        var resp = await client.PostAsync("/clients/client-tidak-ada/config",
            new StringContent("{\"live_interval_ms\":2000}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.Contains("WP-AUTH-010", await resp.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Post_Config_Global_WithSessionAndCsrf_Returns200()
    {
        // Alur admin yang sah tetap jalan: set global tanpa client_id.
        var (cookie, csrf) = await Phase2TestHelpers.LoginAsync(
            _fixture.AnonymousHttpClient, _fixture.TestAdminPassword);
        using var client = Phase2TestHelpers.AuthedClient(
            _fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);
        var resp = await client.PostAsJsonAsync("/config", new { live_interval_ms = 3000 });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Contains("\"scope\":\"global\"", await resp.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Post_ClientConfig_WithKnownClient_Returns200()
    {
        var (cookie, csrf) = await Phase2TestHelpers.LoginAsync(
            _fixture.AnonymousHttpClient, _fixture.TestAdminPassword);
        using var client = Phase2TestHelpers.AuthedClient(
            _fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);
        var resp = await client.PostAsync($"/clients/{_fixture.TestClientId}/config",
            new StringContent("{\"live_interval_ms\":5000}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }

    [Theory]
    [InlineData("/clients/abc/config", true)]
    [InlineData("/clients/abc-def-123/config", true)]
    [InlineData("/x/config", false)]
    [InlineData("/config", false)]
    [InlineData("/clients/abc/def/config", false)]
    [InlineData("/clients/abc/rename", false)]
    [InlineData("/clients/config", false)]
    public void IsClientConfigPath_ExactMatch(string path, bool expected)
    {
        Assert.Equal(expected, AdminAuthMiddleware.IsClientConfigPath(path));
    }
}
