using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using WorkPulse.Server;
using WorkPulse.Server.Auth;
using WorkPulse.Server.Endpoints;
using Xunit;

namespace WorkPulse.Server.Tests;

/// <summary>
/// Tes H-D2 (audit 26 Des 2026) + M-S6 (audit log admin):
/// POST /logout mencabut sesi, POST /login mengembalikan csrfToken,
/// POST state-changing (/rules, /rename, /config, /logout) wajib membawa
/// header X-CSRF-Token yang cocok dengan sesi (hilang/salah -> 403),
/// respons membawa CSP + X-Frame-Options, dan cookie Secure hanya aktif
/// bila dikonfigurasi untuk TLS (default mati — TLS di LAN belum ada).
/// </summary>
public class AdminSecurityTests : IClassFixture<TestFixture>
{
    private readonly TestFixture _fixture;

    public AdminSecurityTests(TestFixture fixture)
    {
        _fixture = fixture;
    }

    private async Task<(string Cookie, string? CsrfToken)> LoginAsync()
    {
        using var client = new HttpClient { BaseAddress = _fixture.AnonymousHttpClient.BaseAddress };
        var resp = await client.PostAsJsonAsync("/login", new { password = _fixture.TestAdminPassword });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var setCookie = Assert.Single(resp.Headers.GetValues("Set-Cookie"));
        var cookie = setCookie.Split(';')[0];
        string? csrfToken = null;
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        if (doc.RootElement.TryGetProperty("csrfToken", out var csrf))
        {
            csrfToken = csrf.GetString();
        }
        return (cookie, csrfToken);
    }

    private HttpClient ClientWith(string cookie, string? csrfToken)
    {
        var client = new HttpClient { BaseAddress = _fixture.AnonymousHttpClient.BaseAddress };
        client.DefaultRequestHeaders.Add("Cookie", cookie);
        if (csrfToken is not null)
        {
            client.DefaultRequestHeaders.Add("X-CSRF-Token", csrfToken);
        }
        return client;
    }

    [Fact]
    public async Task Login_ReturnsCsrfToken()
    {
        var (_, csrfToken) = await LoginAsync();
        Assert.False(string.IsNullOrWhiteSpace(csrfToken));
    }

    [Fact]
    public async Task GetCsrf_ReturnsSameTokenAsLogin()
    {
        // Dashboard mengambil token dari GET /csrf (bukan dari login.html):
        // harus sama persis dengan token yang dikembalikan POST /login
        // untuk sesi yang sama.
        var (cookie, csrfToken) = await LoginAsync();
        using var client = ClientWith(cookie, null);
        var resp = await client.GetAsync("/csrf");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        Assert.Equal(csrfToken, doc.RootElement.GetProperty("csrfToken").GetString());
    }

    [Fact]
    public async Task GetCsrf_WithoutCookie_Returns401()
    {
        var resp = await _fixture.AnonymousHttpClient.GetAsync("/csrf");
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
    }

    [Fact]
    public async Task Login_Cookie_NotSecure_ByDefault()
    {
        // Default: TLS di LAN belum ada -> Secure harus MATI, kalau tidak
        // browser tidak pernah mengirim cookie lewat HTTP.
        using var client = new HttpClient { BaseAddress = _fixture.AnonymousHttpClient.BaseAddress };
        var resp = await client.PostAsJsonAsync("/login", new { password = _fixture.TestAdminPassword });
        var setCookie = Assert.Single(resp.Headers.GetValues("Set-Cookie"));
        Assert.DoesNotContain("Secure", setCookie, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Logout_RevokesSession_CookieNoLongerValid()
    {
        var (cookie, csrfToken) = await LoginAsync();
        using var client = ClientWith(cookie, csrfToken);
        var logout = await client.PostAsync("/logout", new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, logout.StatusCode);

        // Cookie yang sama sudah tidak berlaku lagi.
        var after = await client.GetAsync("/clients");
        Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);
    }

    [Fact]
    public async Task Logout_WithoutCsrf_Returns403_SessionStillValid()
    {
        var (cookie, _) = await LoginAsync();
        using var client = ClientWith(cookie, null);
        var logout = await client.PostAsync("/logout", new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Forbidden, logout.StatusCode);

        // Sesi TIDAK tercabut: logout yang ditolak CSRF tidak logout.
        var still = await client.GetAsync("/clients");
        Assert.Equal(HttpStatusCode.OK, still.StatusCode);
    }

    [Fact]
    public async Task Logout_WithWrongCsrf_Returns403()
    {
        var (cookie, _) = await LoginAsync();
        using var client = ClientWith(cookie, "token-salah");
        var logout = await client.PostAsync("/logout", new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Forbidden, logout.StatusCode);
    }

    [Fact]
    public async Task Logout_WithoutCookie_Returns401()
    {
        var logout = await _fixture.AnonymousHttpClient.PostAsync("/logout",
            new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, logout.StatusCode);
    }

    [Fact]
    public async Task PostRules_WithoutCsrf_Returns403()
    {
        var (cookie, _) = await LoginAsync();
        using var client = ClientWith(cookie, null);
        var resp = await client.PostAsJsonAsync("/rules",
            new { action = "upsert", kind = "app", pattern = "csrf-test.exe", category = "kerja" });
        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
    }

    [Fact]
    public async Task PostRules_WithWrongCsrf_Returns403()
    {
        var (cookie, _) = await LoginAsync();
        using var client = ClientWith(cookie, "token-salah");
        var resp = await client.PostAsJsonAsync("/rules",
            new { action = "upsert", kind = "app", pattern = "csrf-test.exe", category = "kerja" });
        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
    }

    [Fact]
    public async Task PostRules_WithCsrf_Returns200()
    {
        var (cookie, csrfToken) = await LoginAsync();
        using var client = ClientWith(cookie, csrfToken);
        var resp = await client.PostAsJsonAsync("/rules",
            new { action = "upsert", kind = "app", pattern = "csrf-test.exe", category = "kerja" });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        // Bersihkan: hapus aturan dummy.
        var del = await client.PostAsJsonAsync("/rules",
            new { action = "delete", kind = "app", pattern = "csrf-test.exe" });
        Assert.Equal(HttpStatusCode.OK, del.StatusCode);
    }

    [Fact]
    public async Task Rename_WithoutCsrf_Returns403()
    {
        var (cookie, _) = await LoginAsync();
        using var client = ClientWith(cookie, null);
        var resp = await client.PostAsJsonAsync($"/clients/{_fixture.TestClientId}/rename",
            new { display_name = "PC CSRF" });
        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
    }

    [Fact]
    public async Task PostConfig_WithoutCsrf_Returns403()
    {
        var (cookie, _) = await LoginAsync();
        using var client = ClientWith(cookie, null);
        var resp = await client.PostAsJsonAsync("/config", new { live_interval_ms = 3000 });
        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
    }

    [Fact]
    public async Task PostConfig_WithCsrf_Returns200()
    {
        var (cookie, csrfToken) = await LoginAsync();
        using var client = ClientWith(cookie, csrfToken);
        var resp = await client.PostAsJsonAsync("/config", new { live_interval_ms = 3000 });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }

    [Fact]
    public async Task SecurityHeaders_Present_OnHealth_AndLogin()
    {
        var health = await _fixture.AnonymousHttpClient.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        Assert.True(health.Headers.Contains("Content-Security-Policy"));
        Assert.True(health.Headers.TryGetValues("Content-Security-Policy", out var csp));
        Assert.Contains("frame-ancestors 'none'", string.Join(" ", csp));
        Assert.True(health.Headers.TryGetValues("X-Frame-Options", out var xfo));
        Assert.Contains("DENY", string.Join(" ", xfo));

        var login = await _fixture.AnonymousHttpClient.GetAsync("/login.html");
        Assert.True(login.Headers.Contains("Content-Security-Policy"));
        Assert.True(login.Headers.Contains("X-Frame-Options"));
    }

    [Fact]
    public void AdminAuthService_RevokeSession_InvalidatesSession_AndCsrf()
    {
        var auth = new AdminAuthService(_fixture.TestAdminPasswordHash);
        var token = auth.CreateSession();
        Assert.True(auth.ValidateSession(token));
        Assert.True(auth.TryGetCsrfToken(token, out var csrf));
        Assert.False(string.IsNullOrWhiteSpace(csrf));
        Assert.True(auth.ValidateCsrfToken(token, csrf));
        Assert.False(auth.ValidateCsrfToken(token, "salah"));
        Assert.False(auth.ValidateCsrfToken(token, null));

        Assert.True(auth.RevokeSession(token));
        Assert.False(auth.ValidateSession(token));
        Assert.False(auth.ValidateCsrfToken(token, csrf));
        Assert.False(auth.RevokeSession(token));
    }

    [Fact]
    public async Task CookieSecure_True_WhenConfigured_SetsSecureFlag()
    {
        // LoginEndpoints di-resolve dari DI dengan WorkPulse:CookieSecure=true:
        // Set-Cookie harus membawa flag Secure (dipakai bila TLS sudah aktif).
        var dataRoot = Path.Combine(Path.GetTempPath(), $"workpulse-secure-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataRoot);
        var tokensFile = Path.Combine(dataRoot, "tokens.json");
        File.WriteAllText(tokensFile, "{}");
        try
        {
            var builder = WebApplication.CreateBuilder();
            builder.Configuration["WorkPulse:CookieSecure"] = "true";
            AppBuilder.ConfigureServices(builder, dataRoot, tokensFile);
            await using var app = builder.Build();
            var endpoints = app.Services.GetRequiredService<LoginEndpoints>();

            var context = new DefaultHttpContext();
            context.RequestServices = new ServiceCollection()
                .AddLogging()
                .Configure<JsonOptions>(_ => { })
                .BuildServiceProvider();
            var body = JsonSerializer.Serialize(new { password = _fixture.TestAdminPassword });
            var bytes = Encoding.UTF8.GetBytes(body);
            context.Request.Body = new MemoryStream(bytes);
            context.Request.ContentLength = bytes.Length;
            context.Response.Body = new MemoryStream();

            var result = await endpoints.HandleLoginAsync(context.Request, CancellationToken.None);
            await result.ExecuteAsync(context);
            Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
            var setCookie = context.Response.Headers["Set-Cookie"].ToString();
            Assert.Contains("Secure", setCookie, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(dataRoot, true); } catch { }
        }
    }
}
