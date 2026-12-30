using System.Net;
using System.Net.Http.Json;
using System.Text;
using Xunit;

namespace WorkPulse.Server.Tests;

/// <summary>
/// Tes Fase 2.2 — rate limit ingest + live (M-S5, WP-AUTH-009).
/// Class TERPISAH dengan fixture sendiri: banjir di sini menghabiskan
/// kuota limiter aplikasi ini, jadi tidak boleh berbagi fixture dengan
/// tes lain. Batas: live 120/menit/client, ingest 60/menit/client,
/// 600/menit/IP.
///
/// Jumlah request dipilih dengan prinsip pigeonhole supaya 429 DIJAMIN
/// muncul walau banjir melewati batas menit: live 300 request (batas 120
/// → di menit mana pun paling banyak 120 lolos tanpa 429, jadi 300 request
/// pasti memicu 429 di salah satu menit); ingest 150 request (batas 60 →
/// 150 pasti memicu 429). Total 450 + beberapa request lain &lt; 600
/// (batas per-IP), jadi batas per-IP tidak ikut terpicu di sini.
/// </summary>
public class RateLimitTests : IClassFixture<TestFixture>
{
    private readonly TestFixture _fixture;

    public RateLimitTests(TestFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task Flood_Live_Returns429_WithRetryAfter()
    {
        // Tanpa auth sekalipun banjir harus dibatasi middleware — endpoint
        // menjawab 401 untuk request yang lolos limiter, 429 sesudahnya.
        var anon = _fixture.AnonymousHttpClient;
        var saw401 = false;
        var saw429 = false;
        string? retryAfter = null;
        string? code429Body = null;

        for (var i = 0; i < 300; i++)
        {
            using var resp = await anon.PostAsync("/live/flood-client-live", Phase2TestHelpers.LiveBody());
            if (resp.StatusCode == HttpStatusCode.Unauthorized)
            {
                saw401 = true;
            }
            else if (resp.StatusCode == (HttpStatusCode)429)
            {
                saw429 = true;
                retryAfter = resp.Headers.TryGetValues("Retry-After", out var values)
                    ? string.Join(",", values)
                    : null;
                code429Body ??= await resp.Content.ReadAsStringAsync();
            }
            else
            {
                Assert.Fail($"Status tak terduga saat banjir /live: {(int)resp.StatusCode}");
            }
        }

        Assert.True(saw401, "Request awal banjir /live harus sampai ke endpoint (401), bukan langsung 429.");
        Assert.True(saw429, "Banjir 300 request /live harus memicu 429 (WP-AUTH-009).");
        Assert.False(string.IsNullOrWhiteSpace(retryAfter), "Respons 429 harus membawa header Retry-After.");
        Assert.Contains("WP-AUTH-009", code429Body ?? "");
    }

    [Fact]
    public async Task Flood_Ingest_Returns429_WithRetryAfter()
    {
        var anon = _fixture.AnonymousHttpClient;
        var saw401 = false;
        var saw429 = false;

        for (var i = 0; i < 150; i++)
        {
            using var content = new StringContent(
                Phase2TestHelpers.MakeEnvelope(), Encoding.UTF8, "application/json");
            using var resp = await anon.PostAsync(
                "/ingest/flood-client-ingest/activity/2026-12-23", content);
            if (resp.StatusCode == HttpStatusCode.Unauthorized)
            {
                saw401 = true;
            }
            else if (resp.StatusCode == (HttpStatusCode)429)
            {
                saw429 = true;
                Assert.True(resp.Headers.Contains("Retry-After"));
                Assert.Contains("WP-AUTH-009", await resp.Content.ReadAsStringAsync());
            }
            else
            {
                Assert.Fail($"Status tak terduga saat banjir /ingest: {(int)resp.StatusCode}");
            }
        }

        Assert.True(saw401, "Request awal banjir /ingest harus sampai ke endpoint (401).");
        Assert.True(saw429, "Banjir 150 request /ingest harus memicu 429 (WP-AUTH-009).");
    }

    [Fact]
    public async Task LegitClient_UnaffectedByOtherClientsFlood()
    {
        // Client yang sah (token valid, client_id berbeda dari yang
        // dibanjiri) tetap 200 — batas dihitung per client_id, bukan global.
        using var client = new HttpClient { BaseAddress = _fixture.AnonymousHttpClient.BaseAddress };
        client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _fixture.TestToken);
        var resp = await client.PostAsync($"/live/{_fixture.TestClientId}", Phase2TestHelpers.LiveBody());
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }

    [Fact]
    public void Limiter_Unit_BucketsAreIndependent()
    {
        // Unit: batas live tidak menghabiskan batas ingest, dan sebaliknya.
        var limiter = new WorkPulse.Server.Auth.ClientRateLimiter();
        for (var i = 0; i < WorkPulse.Server.Auth.ClientRateLimiter.LiveLimitPerMinute; i++)
        {
            Assert.True(limiter.TryAcquireLive("c1", "10.0.0.1", out _));
        }

        Assert.False(limiter.TryAcquireLive("c1", "10.0.0.1", out var retryAfter));
        Assert.True(retryAfter >= 1);
        // Ingest client yang sama masih punya kuota penuh.
        Assert.True(limiter.TryAcquireIngest("c1", "10.0.0.1", out _));
    }
}
