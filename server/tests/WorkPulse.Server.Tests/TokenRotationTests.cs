using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace WorkPulse.Server.Tests;

/// <summary>
/// Tes Fase 2.4 — rotasi + pencabutan token enrollment (M-O7, WP-UPL-019)
/// dan reload tokens.json (WP-UPL-018).
/// Tes yang mengubah token memakai fixture INLINE sendiri (bukan fixture
/// class): rotasi token fixture class akan merusak tes lain yang memakai
/// token yang sama.
/// </summary>
public class TokenRotationTests : IClassFixture<TestFixture>
{
    private readonly TestFixture _fixture;

    public TokenRotationTests(TestFixture fixture)
    {
        _fixture = fixture;
    }

    private static async Task<TestFixture> NewFixtureAsync()
    {
        var fixture = new TestFixture();
        await fixture.InitializeAsync();
        return fixture;
    }

    private static HttpClient BearerClient(TestFixture fixture, string token)
    {
        var client = new HttpClient { BaseAddress = fixture.AnonymousHttpClient.BaseAddress };
        client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<string> RotateAsync(HttpClient admin, string clientId)
    {
        var resp = await admin.PostAsJsonAsync("/admin/tokens/rotate", new { client_id = clientId });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var token = doc.RootElement.GetProperty("token").GetString();
        Assert.False(string.IsNullOrWhiteSpace(token));
        return token!;
    }

    [Fact]
    public async Task Rotate_OldTokenRejected_NewTokenAccepted()
    {
        var fixture = await NewFixtureAsync();
        try
        {
            var (cookie, csrf) = await Phase2TestHelpers.LoginAsync(
                fixture.AnonymousHttpClient, fixture.TestAdminPassword);
            using var admin = Phase2TestHelpers.AuthedClient(
                fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);

            // Token lama masih berlaku sebelum rotasi.
            using (var oldClient = BearerClient(fixture, fixture.TestToken))
            {
                var before = await oldClient.PostAsync($"/live/{fixture.TestClientId}", Phase2TestHelpers.LiveBody());
                Assert.Equal(HttpStatusCode.OK, before.StatusCode);
            }

            var newToken = await RotateAsync(admin, fixture.TestClientId);
            Assert.NotEqual(fixture.TestToken, newToken);

            // Token LAMA ditolak (401) di /live dan /ingest.
            using (var oldClient = BearerClient(fixture, fixture.TestToken))
            {
                var liveOld = await oldClient.PostAsync($"/live/{fixture.TestClientId}", Phase2TestHelpers.LiveBody());
                Assert.Equal(HttpStatusCode.Unauthorized, liveOld.StatusCode);
                Assert.Contains("WP-UPL-001", await liveOld.Content.ReadAsStringAsync());
            }

            // Token BARU diterima.
            using (var newClient = BearerClient(fixture, newToken))
            {
                var liveNew = await newClient.PostAsync($"/live/{fixture.TestClientId}", Phase2TestHelpers.LiveBody());
                Assert.Equal(HttpStatusCode.OK, liveNew.StatusCode);
            }
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task Revoke_TokenRejected_ClientDisappearsFromList()
    {
        var fixture = await NewFixtureAsync();
        try
        {
            var (cookie, csrf) = await Phase2TestHelpers.LoginAsync(
                fixture.AnonymousHttpClient, fixture.TestAdminPassword);
            using var admin = Phase2TestHelpers.AuthedClient(
                fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);

            var listBefore = await admin.GetAsync("/admin/tokens");
            Assert.Contains(fixture.TestClientId, await listBefore.Content.ReadAsStringAsync());

            var revoke = await admin.PostAsJsonAsync("/admin/tokens/revoke",
                new { client_id = fixture.TestClientId });
            Assert.Equal(HttpStatusCode.OK, revoke.StatusCode);

            using var oldClient = BearerClient(fixture, fixture.TestToken);
            var live = await oldClient.PostAsync($"/live/{fixture.TestClientId}", Phase2TestHelpers.LiveBody());
            Assert.Equal(HttpStatusCode.Unauthorized, live.StatusCode);

            var listAfter = await admin.GetAsync("/admin/tokens");
            Assert.DoesNotContain(fixture.TestClientId, await listAfter.Content.ReadAsStringAsync());
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task Rotate_UnknownClient_Returns404()
    {
        var (cookie, csrf) = await Phase2TestHelpers.LoginAsync(
            _fixture.AnonymousHttpClient, _fixture.TestAdminPassword);
        using var admin = Phase2TestHelpers.AuthedClient(
            _fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);
        var resp = await admin.PostAsJsonAsync("/admin/tokens/rotate",
            new { client_id = "client-tidak-ada" });
        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        Assert.Contains("WP-UPL-019", await resp.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Revoke_UnknownClient_Returns404()
    {
        var (cookie, csrf) = await Phase2TestHelpers.LoginAsync(
            _fixture.AnonymousHttpClient, _fixture.TestAdminPassword);
        using var admin = Phase2TestHelpers.AuthedClient(
            _fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);
        var resp = await admin.PostAsJsonAsync("/admin/tokens/revoke",
            new { client_id = "client-tidak-ada" });
        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
    }

    [Fact]
    public async Task TokenAdmin_WithoutSession_Returns401()
    {
        // Client baru: jangan pakai AnonymousHttpClient fixture yang mungkin
        // menyimpan cookie login dari tes lain (lihat Phase2AuthTests).
        using var anon = new HttpClient { BaseAddress = _fixture.AnonymousHttpClient.BaseAddress };
        var resp = await anon.PostAsJsonAsync("/admin/tokens/rotate",
            new { client_id = _fixture.TestClientId });
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        var list = await anon.GetAsync("/admin/tokens");
        Assert.Equal(HttpStatusCode.Unauthorized, list.StatusCode);
    }

    [Fact]
    public async Task TokenAdmin_WithSession_WithoutCsrf_Returns403()
    {
        var (cookie, _) = await Phase2TestHelpers.LoginAsync(
            _fixture.AnonymousHttpClient, _fixture.TestAdminPassword);
        using var admin = Phase2TestHelpers.AuthedClient(
            _fixture.AnonymousHttpClient.BaseAddress, cookie, csrfToken: null);
        var resp = await admin.PostAsJsonAsync("/admin/tokens/rotate",
            new { client_id = _fixture.TestClientId });
        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
    }

    [Fact]
    public async Task Reload_Tokens_Returns200()
    {
        // WP-UPL-018: token baru di file kini bisa di-reload tanpa restart.
        var (cookie, csrf) = await Phase2TestHelpers.LoginAsync(
            _fixture.AnonymousHttpClient, _fixture.TestAdminPassword);
        using var admin = Phase2TestHelpers.AuthedClient(
            _fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);
        var resp = await admin.PostAsync("/admin/tokens/reload",
            new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        Assert.Equal(1, doc.RootElement.GetProperty("clients").GetInt32());
    }
}
