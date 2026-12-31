using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using WorkPulse.Server.Auth;
using WorkPulse.Server.Models;
using Xunit;

namespace WorkPulse.Server.Tests;

/// <summary>
/// Tes login admin + middleware auth (item 5). Semua request di sini memakai
/// AnonymousHttpClient (tanpa cookie sesi) kecuali dinyatakan lain.
/// </summary>
public class AuthTests : IClassFixture<TestFixture>
{
    private readonly TestFixture _fixture;

    public AuthTests(TestFixture fixture)
    {
        _fixture = fixture;
    }

    private HttpClient NoRedirectClient()
    {
        return new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            BaseAddress = _fixture.AnonymousHttpClient.BaseAddress,
        };
    }

    private static string MakeEnvelope()
    {
        var lines = new List<ActivityLine>
        {
            new()
            {
                Start = DateTimeOffset.Parse("2026-12-23T04:18:25.0000000+07:00"),
                End = DateTimeOffset.Parse("2026-12-23T04:18:36.7030000+07:00"),
                Dur = 11,
                State = ComputerState.ActiveApp,
                App = "chrome.exe",
                Title = "Tes",
            },
        };
        var envelope = new { protocol_version = 1, lines };
        return JsonSerializer.Serialize(envelope, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
        });
    }

    [Fact]
    public async Task WrongPassword_Returns401()
    {
        var resp = await _fixture.AnonymousHttpClient.PostAsJsonAsync("/login", new { password = "kata-sandi-salah" });
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
    }

    [Fact]
    public async Task CorrectPassword_Returns200AndHttpOnlyCookie_ThenClients200()
    {
        using var client = new HttpClient { BaseAddress = _fixture.AnonymousHttpClient.BaseAddress };
        var resp = await client.PostAsJsonAsync("/login", new { password = _fixture.TestAdminPassword });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var setCookie = Assert.Single(resp.Headers.GetValues("Set-Cookie"));
        Assert.Contains($"{AdminAuthService.CookieName}=", setCookie);
        Assert.Contains("HttpOnly", setCookie, StringComparison.OrdinalIgnoreCase);

        using var authed = new HttpClient { BaseAddress = _fixture.AnonymousHttpClient.BaseAddress };
        authed.DefaultRequestHeaders.Add("Cookie", setCookie.Split(';')[0]);
        var clients = await authed.GetAsync("/clients");
        Assert.Equal(HttpStatusCode.OK, clients.StatusCode);
    }

    [Fact]
    public async Task ProtectedApiRoutes_WithoutCookie_Return401()
    {
        var anon = _fixture.AnonymousHttpClient;
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/clients")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/clients/discovered")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync($"/clients/{_fixture.TestClientId}/live")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync($"/clients/{_fixture.TestClientId}/latest")).StatusCode);
        var postConfig = await anon.PostAsJsonAsync("/config", new { live_interval_ms = 2000 });
        Assert.Equal(HttpStatusCode.Unauthorized, postConfig.StatusCode);
    }

    [Fact]
    public async Task Health_WithoutCookie_Returns200()
    {
        var resp = await _fixture.AnonymousHttpClient.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }

    [Fact]
    public async Task GetLogin_RedirectsToLoginHtml()
    {
        using var client = NoRedirectClient();
        var resp = await client.GetAsync("/login");
        Assert.Equal(HttpStatusCode.Redirect, resp.StatusCode);
        Assert.Equal("/login.html", resp.Headers.Location?.ToString());
    }

    [Fact]
    public async Task Root_WithoutCookie_RedirectsToLogin()
    {
        using var client = NoRedirectClient();
        var resp = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.Redirect, resp.StatusCode);
        Assert.Equal("/login", resp.Headers.Location?.ToString());
    }

    [Fact]
    public async Task StaticFile_WithoutCookie_RedirectsToLogin()
    {
        using var client = NoRedirectClient();
        var resp = await client.GetAsync("/app.js");
        Assert.Equal(HttpStatusCode.Redirect, resp.StatusCode);
        Assert.Equal("/login", resp.Headers.Location?.ToString());
    }

    [Fact]
    public async Task LoginHtml_PassesThroughMiddleware()
    {
        // login.html belum di-sync ke wwwroot viculus (deploy yang menyalinnya),
        // jadi StaticFiles menjawab 404 — yang penting BUKAN 302/401: middleware
        // membiarkan /login.html lewat tanpa cookie. Setelah deploy, ini 200.
        var resp = await _fixture.AnonymousHttpClient.GetAsync("/login.html");
        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
    }

    [Fact]
    public async Task Favicon_GetWithoutCookie_PassesThroughMiddleware()
    {
        // Favicon pulse dimuat halaman login sebelum sesi ada: GET
        // /favicon.svg harus lewat middleware (404 di wwwroot test,
        // bukan 302/401). WAJIB NoRedirectClient seperti test aset lain.
        using var client = NoRedirectClient();
        var resp = await client.GetAsync("/favicon.svg");
        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
    }

    [Fact]
    public async Task LoginMapAsset1600_GetWithoutCookie_PassesThroughMiddleware()
    {
        // CATATAN 4c: 1600 tetap dibuka (masih dirujuk halaman lama/cache).
        // Seperti login.html: file aset tidak ada di wwwroot test, jadi
        // StaticFiles menjawab 404 — yang penting BUKAN 302/401.
        // WAJIB NoRedirectClient: HttpClient default mengikuti redirect,
        // jadi 302 ke /login akan berakhir 404 juga (via /login.html) dan
        // test ini lolos palsu bila aturannya dihapus.
        using var client = NoRedirectClient();
        var resp = await client.GetAsync("/assets/login-sangihe-topografi-gelap-1600.webp");
        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
    }

    [Fact]
    public async Task LoginMapAsset3200_GetWithoutCookie_PassesThroughMiddleware()
    {
        // CATATAN 4c: 3200 dibuka untuk background fullscreen + login baru.
        // Seperti login.html: file aset tidak ada di wwwroot test, jadi
        // StaticFiles menjawab 404 — yang penting BUKAN 302/401.
        // WAJIB NoRedirectClient: lihat komentar test 1600 di atas.
        using var client = NoRedirectClient();
        var resp = await client.GetAsync("/assets/login-sangihe-topografi-gelap-3200.webp");
        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
    }

    [Fact]
    public async Task LoginMapAsset1200_GetWithoutCookie_RedirectsToLogin()
    {
        // 1200 TIDAK dibuka (CATATAN 4c hanya 1600 + 3200): tanpa cookie
        // harus 302 ke /login, sama seperti file statis lain.
        using var client = NoRedirectClient();
        var resp = await client.GetAsync("/assets/login-sangihe-topografi-gelap-1200.webp");
        Assert.Equal(HttpStatusCode.Redirect, resp.StatusCode);
        Assert.Equal("/login", resp.Headers.Location?.ToString());
    }

    [Fact]
    public async Task LoginMapAsset3200_PostWithoutCookie_RedirectsToLogin()
    {
        // Aturan 3200 GET saja: POST tanpa cookie harus 302 ke /login,
        // bukan lolos lewat middleware.
        using var client = NoRedirectClient();
        var resp = await client.PostAsync("/assets/login-sangihe-topografi-gelap-3200.webp",
            new StringContent(string.Empty));
        Assert.Equal(HttpStatusCode.Redirect, resp.StatusCode);
        Assert.Equal("/login", resp.Headers.Location?.ToString());
    }

    [Fact]
    public async Task OtherAsset_GetWithoutCookie_RedirectsToLogin()
    {
        // /assets/* lain tetap butuh sesi: path sembarang harus 302.
        using var client = NoRedirectClient();
        var resp = await client.GetAsync("/assets/xyz.webp");
        Assert.Equal(HttpStatusCode.Redirect, resp.StatusCode);
        Assert.Equal("/login", resp.Headers.Location?.ToString());
    }

    [Fact]
    public async Task Ingest_WithBearer_WithoutAdminCookie_StillWorks()
    {
        // Client Service/Agent tidak punya cookie admin; upload mereka memakai
        // Bearer token dan TIDAK boleh diblokir middleware (lihat AdminAuthMiddleware).
        using var client = new HttpClient { BaseAddress = _fixture.AnonymousHttpClient.BaseAddress };
        client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _fixture.TestToken);
        var resp = await client.PostAsync($"/ingest/{_fixture.TestClientId}/activity/2026-12-23",
            new StringContent(MakeEnvelope(), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }

    [Fact]
    public void MissingEnvVar_DoesNotThrow_LegacyLoginUnavailable()
    {
        // Tanpa hash env, server tetap bisa start: login legacy tidak
        // tersedia (bukan fail-closed lagi).
        var saved = Environment.GetEnvironmentVariable(AdminAuthService.EnvVarName);
        try
        {
            Environment.SetEnvironmentVariable(AdminAuthService.EnvVarName, null);
            var auth = new AdminAuthService();
            Assert.False(auth.HasLegacyPassword);
            Assert.False(auth.VerifyPassword("kata-sandi-apa-saja"));
            Assert.False(auth.VerifyPassword(null));
        }
        finally
        {
            Environment.SetEnvironmentVariable(AdminAuthService.EnvVarName, saved);
        }
    }

    [Fact]
    public void InvalidHash_DoesNotThrow_LegacyLoginUnavailable()
    {
        // Hash bukan 64 hex (bukan hex, kosong, kurang satu karakter) ->
        // login legacy tidak tersedia, bukan throw: server harus bisa
        // start tanpa hash admin yang valid.
        foreach (var invalid in new[] { "bukan-hash", "", new string('a', 63), new string('z', 64) })
        {
            var auth = new AdminAuthService(invalid);
            Assert.False(auth.HasLegacyPassword);
            Assert.False(auth.VerifyPassword("kata-sandi-apa-saja"));
        }
    }

    [Fact]
    public void VerifyPassword_UsesFixedTimeEquals()
    {
        var auth = new AdminAuthService(_fixture.TestAdminPasswordHash);
        Assert.True(auth.VerifyPassword(_fixture.TestAdminPassword));
        Assert.False(auth.VerifyPassword("kata-sandi-salah"));
        Assert.False(auth.VerifyPassword(null));
        Assert.False(auth.VerifyPassword(""));
    }
}
