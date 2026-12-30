using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using WorkPulse.Server.Auth;
using Xunit;

namespace WorkPulse.Server.Tests;

/// <summary>
/// Tes Fase 3.2 — penerbitan token untuk client BARU (WP-UPL-019):
/// POST /admin/tokens/issue. Tes yang mengubah token memakai fixture
/// INLINE sendiri (bukan fixture class): issue menambah client ke
/// tokens.json fixture dan tidak boleh mengganggu tes lain.
/// </summary>
public class TokenIssueTests : IClassFixture<TestFixture>
{
    private readonly TestFixture _fixture;

    public TokenIssueTests(TestFixture fixture)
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

    private static async Task<(string ClientId, string Token)> IssueAsync(HttpClient admin, object body)
    {
        var resp = await admin.PostAsJsonAsync("/admin/tokens/issue", body);
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var clientId = doc.RootElement.GetProperty("client_id").GetString();
        var token = doc.RootElement.GetProperty("token").GetString();
        Assert.False(string.IsNullOrWhiteSpace(clientId));
        Assert.False(string.IsNullOrWhiteSpace(token));
        return (clientId!, token!);
    }

    [Fact]
    public async Task Issue_NewClient_Returns201_TokenUsable()
    {
        var fixture = await NewFixtureAsync();
        try
        {
            var (cookie, csrf) = await Phase2TestHelpers.LoginAsync(
                fixture.AnonymousHttpClient, fixture.TestAdminPassword);
            using var admin = Phase2TestHelpers.AuthedClient(
                fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);

            var (clientId, token) = await IssueAsync(admin, new { client_id = "pc-baru-1" });
            Assert.Equal("pc-baru-1", clientId);

            // Token hasil issue langsung valid di /live.
            using (var client = BearerClient(fixture, token))
            {
                var live = await client.PostAsync($"/live/{clientId}", Phase2TestHelpers.LiveBody());
                Assert.Equal(HttpStatusCode.OK, live.StatusCode);
            }

            // Client baru muncul di daftar token.
            var list = await admin.GetAsync("/admin/tokens");
            Assert.Contains("pc-baru-1", await list.Content.ReadAsStringAsync());
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task Issue_NoClientId_GeneratesGuid()
    {
        var fixture = await NewFixtureAsync();
        try
        {
            var (cookie, csrf) = await Phase2TestHelpers.LoginAsync(
                fixture.AnonymousHttpClient, fixture.TestAdminPassword);
            using var admin = Phase2TestHelpers.AuthedClient(
                fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);

            var (clientId, token) = await IssueAsync(admin, new { });
            Assert.True(Guid.TryParse(clientId, out _));

            using var client = BearerClient(fixture, token);
            var live = await client.PostAsync($"/live/{clientId}", Phase2TestHelpers.LiveBody());
            Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task Issue_Duplicate_Returns409()
    {
        var fixture = await NewFixtureAsync();
        try
        {
            var (cookie, csrf) = await Phase2TestHelpers.LoginAsync(
                fixture.AnonymousHttpClient, fixture.TestAdminPassword);
            using var admin = Phase2TestHelpers.AuthedClient(
                fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);

            await IssueAsync(admin, new { client_id = "pc-duplikat" });
            var dup = await admin.PostAsJsonAsync("/admin/tokens/issue", new { client_id = "pc-duplikat" });
            Assert.Equal(HttpStatusCode.Conflict, dup.StatusCode);
            Assert.Contains("WP-UPL-019", await dup.Content.ReadAsStringAsync());
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task Issue_WithoutSession_Returns401()
    {
        using var anon = new HttpClient { BaseAddress = _fixture.AnonymousHttpClient.BaseAddress };
        var resp = await anon.PostAsJsonAsync("/admin/tokens/issue", new { client_id = "pc-anon" });
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
    }

    [Fact]
    public async Task Issue_WithSession_WithoutCsrf_Returns403()
    {
        var (cookie, _) = await Phase2TestHelpers.LoginAsync(
            _fixture.AnonymousHttpClient, _fixture.TestAdminPassword);
        using var admin = Phase2TestHelpers.AuthedClient(
            _fixture.AnonymousHttpClient.BaseAddress, cookie, csrfToken: null);
        var resp = await admin.PostAsJsonAsync("/admin/tokens/issue", new { client_id = "pc-nocsrf" });
        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
    }

    [Fact]
    public void Register_ReadOnlyDirectory_ThrowsUnauthorizedAccess()
    {
        // TokenStore.Save menulis file sementara di direktori yang sama
        // dengan tokens.json: direktori read-only → tulis gagal dengan
        // UnauthorizedAccessException (bukan IOException) — inilah yang
        // membuat issue live 500 sebelum Dockerfile chown /app (Fase 3.2).
        // Hanya Unix: SetUnixFileMode tidak ada di Windows (CI
        // windows-latest) — di sana tes ini lewat tanpa menguji apa pun.
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        var dir = Path.Combine(Path.GetTempPath(), "wp-issue-ro-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.SetUnixFileMode(dir,
                UnixFileMode.UserRead | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            var store = new TokenStore(Path.Combine(dir, "tokens.json"));
            Assert.Throws<UnauthorizedAccessException>(() => store.Register("pc-ro"));
        }
        finally
        {
            File.SetUnixFileMode(dir,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            Directory.Delete(dir, recursive: true);
        }
    }
}
