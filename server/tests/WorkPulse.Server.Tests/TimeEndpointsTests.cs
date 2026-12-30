using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using WorkPulse.Server.Endpoints;
using WorkPulse.Server.Services;
using WorkPulse.Server.Storage;
using Xunit;

namespace WorkPulse.Server.Tests;

/// <summary>
/// Tes endpoint zona waktu server (GET/POST /admin/timezone) + field
/// server_time di GET /clients/{id}/config (patokan sinkronisasi client).
/// </summary>
public class TimeEndpointsTests : IClassFixture<TestFixture>
{
    private readonly TestFixture _fixture;

    public TimeEndpointsTests(TestFixture fixture)
    {
        _fixture = fixture;
    }

    private static string TempSettingsPath()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"workpulse-time-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "timezone.json");
    }

    private static TimeEndpoints CreateEndpoints(string settingsPath)
    {
        var serverTime = new ServerTime(settingsPath);
        var dbDir = Path.Combine(Path.GetTempPath(), $"workpulse-time-test-db-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dbDir);
        var storage = new SqliteStorage(Path.Combine(dbDir, "workpulse.db"));
        return new TimeEndpoints(serverTime, storage, NullLogger<TimeEndpoints>.Instance);
    }

    private static async Task<(int StatusCode, string Body)> ExecuteAsync(IResult result)
    {
        var context = new DefaultHttpContext();
        context.RequestServices = new ServiceCollection()
            .AddLogging()
            .Configure<JsonOptions>(_ => { })
            .BuildServiceProvider();
        context.Response.Body = new MemoryStream();
        await result.ExecuteAsync(context);
        context.Response.Body.Seek(0, SeekOrigin.Begin);
        var body = await new StreamReader(context.Response.Body).ReadToEndAsync();
        return (context.Response.StatusCode, body);
    }

    private static async Task<(int StatusCode, string Body)> PostAsync(TimeEndpoints endpoints, string json)
    {
        var context = new DefaultHttpContext();
        var bytes = Encoding.UTF8.GetBytes(json);
        context.Request.Body = new MemoryStream(bytes);
        context.Request.ContentType = "application/json";
        context.Request.ContentLength = bytes.Length;
        var result = await endpoints.SetTimezoneAsync(context.Request);
        return await ExecuteAsync(result);
    }

    [Fact]
    public async Task GetTimezone_Default_ReturnsLocalZoneAndServerTime()
    {
        var endpoints = CreateEndpoints(TempSettingsPath());
        var (status, body) = await ExecuteAsync(endpoints.GetTimezone());

        Assert.Equal(200, status);
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        Assert.Equal(TimeZoneInfo.Local.Id, root.GetProperty("zone_id").GetString());
        Assert.False(root.GetProperty("is_overridden").GetBoolean());
        Assert.True(DateTimeOffset.TryParse(root.GetProperty("server_time").GetString(), out _));
        Assert.True(DateTimeOffset.TryParse(root.GetProperty("server_time_utc").GetString(), out var utc));
        Assert.True(Math.Abs((utc - DateTimeOffset.UtcNow).TotalSeconds) < 5);
    }

    [Fact]
    public async Task SetTimezone_ValidZone_SetsOverride()
    {
        var endpoints = CreateEndpoints(TempSettingsPath());
        var (status, body) = await PostAsync(endpoints, "{\"zone_id\":\"Asia/Makassar\"}");

        Assert.Equal(200, status);
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        Assert.Equal("Asia/Makassar", root.GetProperty("zone_id").GetString());
        Assert.True(root.GetProperty("is_overridden").GetBoolean());
    }

    [Fact]
    public async Task SetTimezone_UnknownZone_Returns400()
    {
        var endpoints = CreateEndpoints(TempSettingsPath());
        var (status, body) = await PostAsync(endpoints, "{\"zone_id\":\"Zona/TidakAda\"}");

        Assert.Equal(400, status);
        using var doc = JsonDocument.Parse(body);
        Assert.Contains("Zona/TidakAda", doc.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task SetTimezone_Auto_ClearsOverride()
    {
        var endpoints = CreateEndpoints(TempSettingsPath());
        await PostAsync(endpoints, "{\"zone_id\":\"Asia/Makassar\"}");
        var (status, body) = await PostAsync(endpoints, "{\"zone_id\":\"auto\"}");

        Assert.Equal(200, status);
        using var doc = JsonDocument.Parse(body);
        Assert.False(doc.RootElement.GetProperty("is_overridden").GetBoolean());
        Assert.Equal(TimeZoneInfo.Local.Id, doc.RootElement.GetProperty("zone_id").GetString());
    }

    [Fact]
    public async Task SetTimezone_InvalidJson_Returns400()
    {
        var endpoints = CreateEndpoints(TempSettingsPath());
        var (status, _) = await PostAsync(endpoints, "bukan json");
        Assert.Equal(400, status);
    }

    [Fact]
    public async Task SetTimezone_MissingField_Returns400()
    {
        var endpoints = CreateEndpoints(TempSettingsPath());
        var (status, _) = await PostAsync(endpoints, "{}");
        Assert.Equal(400, status);
    }

    [Fact]
    public async Task GetConfig_IncludesServerTimeUtc()
    {
        using var client = new HttpClient { BaseAddress = _fixture.AnonymousHttpClient.BaseAddress };
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", _fixture.TestToken);
        var resp = await client.GetAsync($"/clients/{_fixture.TestClientId}/config");

        Assert.Equal(System.Net.HttpStatusCode.OK, resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        Assert.True(root.TryGetProperty("server_time", out var serverTime));
        Assert.True(DateTimeOffset.TryParse(serverTime.GetString(), out var parsed));
        Assert.Equal(TimeSpan.Zero, parsed.Offset);
        Assert.True(Math.Abs((parsed - DateTimeOffset.UtcNow).TotalSeconds) < 10);
    }
}
