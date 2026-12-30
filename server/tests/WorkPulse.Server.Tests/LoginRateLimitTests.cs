using System.Net;
using System.Net.Http.Json;
using Xunit;

namespace WorkPulse.Server.Tests;

/// <summary>
/// Tes rate limit login — class TERPISAH dari AuthTests supaya memakai fixture
/// (aplikasi + rate limiter) sendiri: 5 kegagalan di sini tidak mengunci
/// aplikasi yang dipakai tes lain, dan sebaliknya.
/// </summary>
public class LoginRateLimitTests : IClassFixture<TestFixture>
{
    private readonly TestFixture _fixture;

    public LoginRateLimitTests(TestFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task FiveWrongPasswords_ThenLocked()
    {
        var anon = _fixture.AnonymousHttpClient;

        // 5 kegagalan pertama: masing-masing masih 401.
        for (var i = 0; i < 5; i++)
        {
            var resp = await anon.PostAsJsonAsync("/login", new { password = "kata-sandi-salah" });
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        }

        // Percobaan ke-6 — bahkan dengan kata sandi BENAR — terkunci: 429.
        var locked = await anon.PostAsJsonAsync("/login", new { password = _fixture.TestAdminPassword });
        Assert.Equal((HttpStatusCode)429, locked.StatusCode);
        Assert.True(locked.Headers.Contains("Retry-After"));

        // Kata sandi salah pun ikut terkunci.
        var locked2 = await anon.PostAsJsonAsync("/login", new { password = "kata-sandi-salah" });
        Assert.Equal((HttpStatusCode)429, locked2.StatusCode);
    }
}
