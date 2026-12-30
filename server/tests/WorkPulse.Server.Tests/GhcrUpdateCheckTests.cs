using System.Net;
using System.Text.Json;
using WorkPulse.Server.Services;
using Xunit;

namespace WorkPulse.Server.Tests;

/// <summary>
/// Tes Check-for-updates server via GHCR (rilis v1.0.0; terpisah dari cek
/// Agent, di Pengaturan). Semua tes jaringan memakai
/// HttpMessageHandler palsu — tidak ada panggilan ghcr.io sungguhan.
/// </summary>
public class GhcrUpdateCheckTests : IClassFixture<TestFixture>
{
    private readonly TestFixture _fixture;

    public GhcrUpdateCheckTests(TestFixture fixture)
    {
        _fixture = fixture;
    }

    private sealed class QueueHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> _responses = new();

        public int CallCount { get; private set; }

        public void Enqueue(Func<HttpRequestMessage, HttpResponseMessage> response)
            => _responses.Enqueue(response);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            if (_responses.Count == 0)
            {
                throw new InvalidOperationException("Tidak ada respons antrian untuk " + request.RequestUri);
            }

            return Task.FromResult(_responses.Dequeue()(request));
        }
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        public int CallCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            throw new HttpRequestException("tidak ada jaringan (simulasi)");
        }
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(json) };

    private static GhcrUpdateChecker CheckerWithTags(string runningVersion, string tagsJson)
    {
        var handler = new QueueHandler();
        handler.Enqueue(_ => JsonResponse("{\"token\":\"anon-token\"}"));
        handler.Enqueue(_ => JsonResponse(tagsJson));
        return new GhcrUpdateChecker(new HttpClient(handler), new RunningVersion(runningVersion));
    }

    [Theory]
    [InlineData("1.0.0", true)]
    [InlineData("v1.0.0", true)]
    [InlineData("latest", false)]
    [InlineData("1.0.0-rc.1", false)]
    [InlineData("1.0", false)]
    [InlineData("1.0.0.0", false)]
    [InlineData("01.0.0", false)]
    [InlineData("bukan-tag", false)]
    public void IsStableSemver_Cases(string tag, bool expected)
        => Assert.Equal(expected, RunningVersion.IsStableSemver(tag));

    [Fact]
    public void HighestStable_IgnoresLatestPrereleaseAndInvalid()
    {
        var highest = RunningVersion.HighestStable(
            new[] { "latest", "1.0.0", "1.2.0-rc.1", "1.1.0", "bukan-tag", "v1.0.5" });
        Assert.Equal(new Version(1, 1, 0), highest);
    }

    [Fact]
    public async Task CheckAsync_UpdateAvailable_WhenLatestHigher()
    {
        var checker = CheckerWithTags("1.0.0", "{\"tags\":[\"latest\",\"1.0.0\",\"1.0.1\"]}");
        var result = await checker.CheckAsync();
        Assert.True(result.Ok);
        Assert.Equal("1.0.0", result.CurrentVersion);
        Assert.Equal("1.0.1", result.LatestVersion);
        Assert.True(result.UpdateAvailable);
    }

    [Fact]
    public async Task CheckAsync_NoUpdate_WhenRunningIsLatest()
    {
        var checker = CheckerWithTags("1.0.1", "{\"tags\":[\"1.0.0\",\"1.0.1\"]}");
        var result = await checker.CheckAsync();
        Assert.True(result.Ok);
        Assert.False(result.UpdateAvailable);
    }

    [Fact]
    public async Task CheckAsync_NoStableTags_ReturnsWpUpd009()
    {
        var checker = CheckerWithTags("1.0.0", "{\"tags\":[\"latest\",\"1.0.0-rc.1\"]}");
        var result = await checker.CheckAsync();
        Assert.False(result.Ok);
        Assert.Equal("WP-UPD-009", result.Code);
        Assert.Contains("tidak mengembalikan tag", result.Error);
    }

    [Fact]
    public async Task CheckAsync_NetworkFailure_ReturnsWpUpd009()
    {
        var checker = new GhcrUpdateChecker(
            new HttpClient(new ThrowingHandler()), new RunningVersion("1.0.0"));
        var result = await checker.CheckAsync();
        Assert.False(result.Ok);
        Assert.Equal("WP-UPD-009", result.Code);
        Assert.Contains("ghcr.io", result.Error);
    }

    [Fact]
    public async Task CheckAsync_UnknownRunningVersion_ReturnsWpUpd010_WithoutNetwork()
    {
        var handler = new QueueHandler();
        var checker = new GhcrUpdateChecker(new HttpClient(handler), new RunningVersion("dev"));
        var result = await checker.CheckAsync();
        Assert.False(result.Ok);
        Assert.Equal("WP-UPD-010", result.Code);
        Assert.Equal(0, handler.CallCount);
    }

    [Fact]
    public async Task CheckServerEndpoint_UnknownVersion_ReturnsWpUpd010()
    {
        // Tes ini butuh WORKPULSE_IMAGE_VERSION tidak ter-set di
        // lingkungan tes (nilai default "dev").
        Assert.Null(Environment.GetEnvironmentVariable(RunningVersion.EnvironmentVariable));
        var resp = await _fixture.HttpClient.GetAsync("/admin/updates/check-server");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("WP-UPD-010", doc.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task CheckServerEndpoint_WithoutSession_Returns401()
    {
        var resp = await _fixture.AnonymousHttpClient.GetAsync("/admin/updates/check-server");
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
    }
}
