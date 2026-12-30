using System.Net;
using Xunit;

namespace WorkPulse.Server.Tests;

/// <summary>
/// Tes header anti-cache dokumen + API (fix8-C): setelah logout, tombol
/// kembali tidak boleh menampilkan dashboard lama dari cache/bfcache.
/// Middleware AppBuilder.UseNoStoreCacheHeaders memberi no-store pada
/// semua path KECUALI aset statis berekstensi (.js/.css/.webp/...).
/// Alur logout sendiri SUDAH dites di AdminSecurityTests (Logout_RevokesSession
/// 200 + /clients 401; Logout_WithoutCsrf 403 + sesi tetap valid) — tidak
/// diduplikasi di sini.
/// </summary>
public class CacheHeadersTests : IClassFixture<TestFixture>
{
    private readonly TestFixture _fixture;

    public CacheHeadersTests(TestFixture fixture)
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

    private static bool TryGetHeader(HttpResponseMessage resp, string name, out string value)
    {
        value = string.Empty;
        if (resp.Headers.TryGetValues(name, out var values))
        {
            value = string.Join(",", values);
            return true;
        }
        if (resp.Content.Headers.TryGetValues(name, out var contentValues))
        {
            value = string.Join(",", contentValues);
            return true;
        }
        return false;
    }

    private static void AssertNoStore(HttpResponseMessage resp)
    {
        Assert.True(TryGetHeader(resp, "Cache-Control", out var cacheControl),
            "Cache-Control tidak ada");
        Assert.Contains("no-store", cacheControl);
        Assert.True(TryGetHeader(resp, "Pragma", out var pragma),
            "Pragma tidak ada");
        Assert.Contains("no-cache", pragma);
        Assert.True(TryGetHeader(resp, "Expires", out var expires),
            "Expires tidak ada");
        Assert.Contains("0", expires);
    }

    private static void AssertNoCacheHeaders(HttpResponseMessage resp)
    {
        Assert.False(TryGetHeader(resp, "Cache-Control", out _),
            "Cache-Control tidak boleh ada pada aset statis");
        Assert.False(TryGetHeader(resp, "Pragma", out _),
            "Pragma tidak boleh ada pada aset statis");
        Assert.False(TryGetHeader(resp, "Expires", out _),
            "Expires tidak boleh ada pada aset statis");
    }

    [Fact]
    public async Task ProtectedApi_WithValidSession_HasNoStore()
    {
        var resp = await _fixture.HttpClient.GetAsync("/clients");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        AssertNoStore(resp);
    }

    [Fact]
    public async Task ProtectedPage_WithValidSession_HasNoStore()
    {
        // Status tidak di-assert: wwwroot test tidak punya index.html
        // (404) — yang diuji adalah header pada respons halaman lindung.
        var resp = await _fixture.HttpClient.GetAsync("/");
        AssertNoStore(resp);
    }

    [Fact]
    public async Task ProtectedPage_WithoutCookie_RedirectHasNoStore()
    {
        // Kasus tombol-kembali-setelah-logout di level HTTP: redirect
        // 302 ke /login pun harus membawa no-store.
        using var client = NoRedirectClient();
        var resp = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.Redirect, resp.StatusCode);
        Assert.Equal("/login", resp.Headers.Location?.ToString());
        AssertNoStore(resp);
    }

    [Fact]
    public async Task PublicLoginPage_HasNoStore()
    {
        // /login.html publik (404 di test env karena file tidak ada di
        // wwwroot test) — header tetap harus ada.
        var resp = await _fixture.AnonymousHttpClient.GetAsync("/login.html");
        AssertNoStore(resp);
    }

    [Fact]
    public async Task LoginRedirect_HasNoStore()
    {
        using var client = NoRedirectClient();
        var resp = await client.GetAsync("/login");
        Assert.Equal(HttpStatusCode.Redirect, resp.StatusCode);
        Assert.Equal("/login.html", resp.Headers.Location?.ToString());
        AssertNoStore(resp);
    }

    [Fact]
    public async Task Health_HasNoStore()
    {
        var resp = await _fixture.AnonymousHttpClient.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        AssertNoStore(resp);
    }

    [Fact]
    public async Task StaticAsset_WithValidSession_HasNoCacheHeaders()
    {
        // Aset statis dikecualikan dengan sadar (bfcache hanya menyimpan
        // dokumen; aset tidak sensitif) — 404 di test env karena file
        // tidak ada di wwwroot test, yang diuji adalah tidak adanya header.
        var resp = await _fixture.HttpClient.GetAsync("/app.js");
        AssertNoCacheHeaders(resp);
    }

    [Fact]
    public async Task LoginMapAsset3200_HasNoCacheHeaders()
    {
        // Aset peta login publik pun dikecualikan — sama seperti /app.js.
        using var client = NoRedirectClient();
        var resp = await client.GetAsync("/assets/login-sangihe-topografi-gelap-3200.webp");
        AssertNoCacheHeaders(resp);
    }
}
