using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WorkPulse.Core.Domain;
using WorkPulse.Core.Privacy;
using WorkPulse.Service.Configuration;
using WorkPulse.Service.LiveState;
using WorkPulse.Service.Uploader;
using Xunit;

namespace WorkPulse.Service.Tests;

/// <summary>
/// Unit test TimeSync client: hitung offset + status, payload clock_*,
/// refresh config dari server_time, dan auto-adjust jam sistem (fake).
/// Semua tes jalan di Linux; perilaku Windows disimulasikan lewat
/// parameter isWindows (pola yang sama seperti LiveStateWorker).
/// </summary>
public sealed class TimeSyncTests
{
    private sealed class NullScope : IDisposable
    {
        public static readonly NullScope Instance = new();
        public void Dispose()
        {
        }
    }

    private sealed class NullLogger<T> : ILogger<T>
    {
        public static readonly NullLogger<T> Instance = new();
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;
        public bool IsEnabled(LogLevel logLevel) => false;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
        }
    }

    private sealed class FakeTokenStore : ITokenStore
    {
        public string? Token { get; set; } = "tok-123";
        public string? ReadToken() => Token;
        public void WriteToken(string token) => Token = token;
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = new();
        public List<string> RequestBodies { get; } = new();
        public Func<HttpRequestMessage, int, HttpResponseMessage> Responder { get; set; } =
            (_, _) => new HttpResponseMessage(HttpStatusCode.OK);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            RequestBodies.Add(request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            return Responder(request, Requests.Count);
        }
    }

    private sealed class FakeSystemTimeSetter : ISystemTimeSetter
    {
        public List<DateTimeOffset> SetCalls { get; } = new();
        public bool Result { get; set; } = true;
        public bool TrySetUtc(DateTimeOffset utc)
        {
            SetCalls.Add(utc);
            return Result;
        }
    }

    private static readonly DateTimeOffset T0 = new(2026, 12, 25, 11, 18, 4, TimeSpan.FromHours(7));

    private static UploaderOptions TestUploaderOptions() => new()
    {
        Enabled = true,
        ServerBaseUrl = "http://127.0.0.1:5199",
        ClientId = "test-client-1",
    };

    private static StateMachine CreateMachine(FakeClock clock)
    {
        var machine = new WorkPulse.Service.StateMachine(new MockJsonLStateWriter(), clock, NullLogger<WorkPulse.Service.StateMachine>.Instance);
        machine.StartBootLoginScreen();
        return machine;
    }

    private static LiveStateReporter CreateReporter(
        StateMachine machine, FakeClock clock, FakeHandler handler, FakeTokenStore tokenStore,
        ISystemTimeSetter? timeSetter = null, Func<bool>? isWindows = null)
    {
        return new LiveStateReporter(
            machine,
            new ExclusionFilter(),
            Options.Create(TestUploaderOptions()),
            Options.Create(new LiveStateOptions()),
            tokenStore,
            new HttpClient(handler),
            clock,
            NullLogger<LiveStateReporter>.Instance,
            timeSetter,
            isWindows);
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    // ---------- ClockSync.Measure (pure) ----------

    [Fact]
    public void Measure_ClientAhead_ReturnsAhead()
    {
        var server = new DateTimeOffset(2026, 12, 25, 4, 16, 4, TimeSpan.Zero);
        var client = new DateTimeOffset(2026, 12, 25, 4, 18, 4, TimeSpan.Zero);

        var m = ClockSync.Measure(client, server, 60);

        Assert.Equal(120, m.OffsetSeconds);
        Assert.Equal("ahead", m.SyncStatus);
        Assert.True(m.ExceedsThreshold);
        Assert.Equal(60, m.ThresholdSeconds);
    }

    [Fact]
    public void Measure_ClientBehind_ReturnsBehind()
    {
        var server = new DateTimeOffset(2026, 12, 25, 4, 18, 4, TimeSpan.Zero);
        var client = new DateTimeOffset(2026, 12, 25, 4, 16, 4, TimeSpan.Zero);

        var m = ClockSync.Measure(client, server, 60);

        Assert.Equal(-120, m.OffsetSeconds);
        Assert.Equal("behind", m.SyncStatus);
        Assert.True(m.ExceedsThreshold);
    }

    [Fact]
    public void Measure_WithinThreshold_ReturnsSynced()
    {
        var server = new DateTimeOffset(2026, 12, 25, 4, 18, 4, TimeSpan.Zero);
        var client = server.AddSeconds(30);

        var m = ClockSync.Measure(client, server, 60);

        Assert.Equal(30, m.OffsetSeconds);
        Assert.Equal("synced", m.SyncStatus);
        Assert.False(m.ExceedsThreshold);
    }

    [Theory]
    [InlineData(60, "synced", false)]
    [InlineData(-60, "synced", false)]
    [InlineData(61, "ahead", true)]
    [InlineData(-61, "behind", true)]
    public void Measure_ThresholdBoundary(int offsetSeconds, string status, bool exceeds)
    {
        var server = new DateTimeOffset(2026, 12, 25, 4, 18, 4, TimeSpan.Zero);

        var m = ClockSync.Measure(server.AddSeconds(offsetSeconds), server, 60);

        Assert.Equal(offsetSeconds, m.OffsetSeconds);
        Assert.Equal(status, m.SyncStatus);
        Assert.Equal(exceeds, m.ExceedsThreshold);
    }

    [Fact]
    public void Measure_NormalizesZonesToUtc()
    {
        var client = new DateTimeOffset(2026, 12, 25, 11, 18, 4, TimeSpan.FromHours(7));
        var server = new DateTimeOffset(2026, 12, 25, 4, 18, 4, TimeSpan.Zero);

        var m = ClockSync.Measure(client, server, 60);

        Assert.Equal(0, m.OffsetSeconds);
        Assert.Equal("synced", m.SyncStatus);
    }

    // ---------- BuildPayloadJson: field clock_* ----------

    [Fact]
    public void BuildPayloadJson_WithoutMeasurement_ExcludesClockFields()
    {
        var snapshot = new LiveStateSnapshot(ComputerState.ActiveApp, "chrome.exe", "Google Chrome", T0);

        var json = LiveStateReporter.BuildPayloadJson(snapshot, null);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.False(root.TryGetProperty("clock_offset_seconds", out _));
        Assert.False(root.TryGetProperty("clock_last_client_time", out _));
        Assert.False(root.TryGetProperty("clock_server_time", out _));
        Assert.False(root.TryGetProperty("clock_threshold_seconds", out _));
        Assert.False(root.TryGetProperty("clock_exceeds_threshold", out _));
        Assert.False(root.TryGetProperty("clock_sync_status", out _));
    }

    [Fact]
    public void BuildPayloadJson_WithMeasurement_IncludesAllSixClockFields()
    {
        var snapshot = new LiveStateSnapshot(ComputerState.ActiveApp, "chrome.exe", "Google Chrome", T0);
        var measurement = new ClockMeasurement(
            120.5,
            new DateTimeOffset(2026, 12, 25, 4, 18, 4, TimeSpan.Zero),
            new DateTimeOffset(2026, 12, 25, 4, 16, 4, TimeSpan.Zero),
            60, true, "ahead");

        var json = LiveStateReporter.BuildPayloadJson(snapshot, measurement);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal(120.5, root.GetProperty("clock_offset_seconds").GetDouble());
        Assert.Equal(DateTimeOffset.Parse("2026-12-25T04:18:04Z"),
            root.GetProperty("clock_last_client_time").GetDateTimeOffset());
        Assert.Equal(DateTimeOffset.Parse("2026-12-25T04:16:04Z"),
            root.GetProperty("clock_server_time").GetDateTimeOffset());
        Assert.Equal(60, root.GetProperty("clock_threshold_seconds").GetInt32());
        Assert.True(root.GetProperty("clock_exceeds_threshold").GetBoolean());
        Assert.Equal("ahead", root.GetProperty("clock_sync_status").GetString());
    }

    // ---------- RefreshConfigAsync: ukur offset dari server_time ----------

    [Fact]
    public async Task RefreshConfig_MeasuresOffsetFromServerTime()
    {
        var clock = new FakeClock(T0);
        var machine = CreateMachine(clock);
        var handler = new FakeHandler
        {
            Responder = (_, _) => JsonResponse("{\"live_interval_ms\":2000,\"server_time\":\"2026-12-25T04:16:04Z\",\"clock_threshold_seconds\":60}"),
        };
        var reporter = CreateReporter(machine, clock, handler, new FakeTokenStore());

        var ok = await reporter.RefreshConfigAsync();

        Assert.True(ok);
        Assert.Equal(60, reporter.ClockThresholdSeconds);
        var m = reporter.LastClockMeasurement;
        Assert.NotNull(m);
        Assert.Equal(120, m!.OffsetSeconds);
        Assert.Equal("ahead", m.SyncStatus);
        Assert.True(m.ExceedsThreshold);
    }

    [Fact]
    public async Task RefreshConfig_WithoutServerTime_NoMeasurement()
    {
        var clock = new FakeClock(T0);
        var machine = CreateMachine(clock);
        var handler = new FakeHandler
        {
            Responder = (_, _) => JsonResponse("{\"live_interval_ms\":2000}"),
        };
        var reporter = CreateReporter(machine, clock, handler, new FakeTokenStore());

        await reporter.RefreshConfigAsync();

        Assert.Null(reporter.LastClockMeasurement);
        Assert.Equal(60, reporter.ClockThresholdSeconds);
    }

    [Fact]
    public async Task RefreshConfig_InvalidThreshold_UsesDefault60()
    {
        var clock = new FakeClock(T0);
        var machine = CreateMachine(clock);
        var handler = new FakeHandler
        {
            Responder = (_, _) => JsonResponse("{\"live_interval_ms\":2000,\"server_time\":\"2026-12-25T04:16:04Z\",\"clock_threshold_seconds\":9999}"),
        };
        var reporter = CreateReporter(machine, clock, handler, new FakeTokenStore());

        await reporter.RefreshConfigAsync();

        Assert.Equal(60, reporter.ClockThresholdSeconds);
        Assert.NotNull(reporter.LastClockMeasurement);
        Assert.Equal(60, reporter.LastClockMeasurement!.ThresholdSeconds);
    }

    [Fact]
    public async Task SendLive_IncludesClockFields_AfterMeasurement()
    {
        var clock = new FakeClock(T0);
        var machine = CreateMachine(clock);
        machine.OnUserLogon(T0);
        machine.ApplyAgentEvent(T0.AddSeconds(2), ComputerState.ActiveApp, "chrome.exe", "Google Chrome");
        var handler = new FakeHandler
        {
            Responder = (request, _) => request.Method == HttpMethod.Get
                ? JsonResponse("{\"live_interval_ms\":2000,\"server_time\":\"2026-12-25T04:16:04Z\",\"clock_threshold_seconds\":60}")
                : new HttpResponseMessage(HttpStatusCode.OK),
        };
        var reporter = CreateReporter(machine, clock, handler, new FakeTokenStore());

        await reporter.RefreshConfigAsync();
        var ok = await reporter.SendLiveAsync();

        Assert.True(ok);
        using var doc = JsonDocument.Parse(handler.RequestBodies[^1]);
        Assert.Equal(120, doc.RootElement.GetProperty("clock_offset_seconds").GetDouble());
        Assert.Equal("ahead", doc.RootElement.GetProperty("clock_sync_status").GetString());
    }

    [Fact]
    public async Task SendLive_ExcludesClockFields_BeforeMeasurement()
    {
        var clock = new FakeClock(T0);
        var machine = CreateMachine(clock);
        machine.OnUserLogon(T0);
        machine.ApplyAgentEvent(T0.AddSeconds(2), ComputerState.ActiveApp, "chrome.exe", "Google Chrome");
        var handler = new FakeHandler();
        var reporter = CreateReporter(machine, clock, handler, new FakeTokenStore());

        var ok = await reporter.SendLiveAsync();

        Assert.True(ok);
        using var doc = JsonDocument.Parse(handler.RequestBodies[0]);
        Assert.False(doc.RootElement.TryGetProperty("clock_offset_seconds", out _));
    }

    // ---------- Auto-adjust jam sistem ----------

    [Fact]
    public async Task AutoAdjust_CalledWhenExceeds_OnWindows()
    {
        var clock = new FakeClock(T0);
        var machine = CreateMachine(clock);
        var handler = new FakeHandler
        {
            Responder = (_, _) => JsonResponse("{\"live_interval_ms\":2000,\"server_time\":\"2026-12-25T04:16:04Z\",\"clock_threshold_seconds\":60}"),
        };
        var setter = new FakeSystemTimeSetter();
        var reporter = CreateReporter(machine, clock, handler, new FakeTokenStore(), setter, isWindows: () => true);

        await reporter.RefreshConfigAsync();

        Assert.Single(setter.SetCalls);
        Assert.Equal(DateTimeOffset.Parse("2026-12-25T04:16:04Z"), setter.SetCalls[0]);
    }

    [Fact]
    public async Task AutoAdjust_NotCalledWithinThreshold()
    {
        var clock = new FakeClock(T0);
        var machine = CreateMachine(clock);
        var handler = new FakeHandler
        {
            Responder = (_, _) => JsonResponse("{\"live_interval_ms\":2000,\"server_time\":\"2026-12-25T04:17:34Z\",\"clock_threshold_seconds\":60}"),
        };
        var setter = new FakeSystemTimeSetter();
        var reporter = CreateReporter(machine, clock, handler, new FakeTokenStore(), setter, isWindows: () => true);

        await reporter.RefreshConfigAsync();

        Assert.NotNull(reporter.LastClockMeasurement);
        Assert.Equal("synced", reporter.LastClockMeasurement!.SyncStatus);
        Assert.Empty(setter.SetCalls);
    }

    [Fact]
    public async Task AutoAdjust_NotCalledWhenNotWindows()
    {
        var clock = new FakeClock(T0);
        var machine = CreateMachine(clock);
        var handler = new FakeHandler
        {
            Responder = (_, _) => JsonResponse("{\"live_interval_ms\":2000,\"server_time\":\"2026-12-25T04:16:04Z\",\"clock_threshold_seconds\":60}"),
        };
        var setter = new FakeSystemTimeSetter();
        var reporter = CreateReporter(machine, clock, handler, new FakeTokenStore(), setter, isWindows: () => false);

        await reporter.RefreshConfigAsync();

        Assert.NotNull(reporter.LastClockMeasurement);
        Assert.True(reporter.LastClockMeasurement!.ExceedsThreshold);
        Assert.Empty(setter.SetCalls);
    }

    [Fact]
    public void WindowsSystemTimeSetter_ReturnsFalse_WhenNotWindows()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.False(new WindowsSystemTimeSetter().TrySetUtc(DateTimeOffset.UtcNow));
    }
}
