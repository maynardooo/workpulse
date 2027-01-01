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
/// Unit test reporter live-state + worker-nya. Semua tes jalan di Linux
/// (HttpClient difake, platform worker diinjeksi () => true).
/// </summary>
public sealed class LiveStateTests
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
        private readonly object _lock = new();
        private readonly List<HttpRequestMessage> _requests = new();
        private readonly List<string> _requestBodies = new();

        // Snapshot di bawah lock: worker loop menambah request di thread
        // lain sementara tes meng-enumerasi. List asli tidak pernah
        // diekspos, jadi enumerasi tidak pernah balapan dengan Add
        // (InvalidOperationException "collection modified" = flaky).
        public List<HttpRequestMessage> Requests
        {
            get
            {
                lock (_lock)
                {
                    return new List<HttpRequestMessage>(_requests);
                }
            }
        }

        public List<string> RequestBodies
        {
            get
            {
                lock (_lock)
                {
                    return new List<string>(_requestBodies);
                }
            }
        }

        public Func<HttpRequestMessage, int, HttpResponseMessage> Responder { get; set; } =
            (_, _) => new HttpResponseMessage(HttpStatusCode.OK);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            int count;
            lock (_lock)
            {
                _requests.Add(request);
                _requestBodies.Add(body);
                count = _requests.Count;
            }

            return Responder(request, count);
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
        LiveStateOptions? liveOptions = null, UploaderOptions? uploaderOptions = null,
        ServiceOptions? serviceOptions = null, Func<string, string?>? agentVersionReader = null)
    {
        return new LiveStateReporter(
            machine,
            new ExclusionFilter(),
            Options.Create(uploaderOptions ?? TestUploaderOptions()),
            Options.Create(liveOptions ?? new LiveStateOptions()),
            tokenStore,
            new HttpClient(handler),
            clock,
            NullLogger<LiveStateReporter>.Instance,
            serviceOptions: serviceOptions is null ? null : Options.Create(serviceOptions),
            agentVersionReader: agentVersionReader);
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    [Fact]
    public void Snapshot_BootLoginScreen_BeforeLogon()
    {
        var clock = new FakeClock(T0);
        var machine = CreateMachine(clock);

        var snapshot = machine.GetCurrentSnapshot();

        Assert.Equal(ComputerState.BootLoginScreen, snapshot.State);
        Assert.Equal("SYSTEM", snapshot.App);
        Assert.Equal("Windows Sign-in", snapshot.Title);
        Assert.Equal(T0, snapshot.Since);
    }

    [Fact]
    public void Snapshot_MapsOpenInterval_ActiveApp()
    {
        var clock = new FakeClock(T0);
        var machine = CreateMachine(clock);
        machine.OnUserLogon(T0);
        machine.ApplyAgentEvent(T0.AddSeconds(2), ComputerState.ActiveApp, "chrome.exe", "Google Chrome");

        var snapshot = machine.GetCurrentSnapshot();

        Assert.Equal(ComputerState.ActiveApp, snapshot.State);
        Assert.Equal("chrome.exe", snapshot.App);
        Assert.Equal("Google Chrome", snapshot.Title);
        Assert.Equal(T0.AddSeconds(2), snapshot.Since);
    }

    [Fact]
    public void Snapshot_MapsOpenInterval_Idle()
    {
        var clock = new FakeClock(T0);
        var machine = CreateMachine(clock);
        machine.OnUserLogon(T0);
        machine.ApplyAgentEvent(T0.AddSeconds(2), ComputerState.ActiveApp, "chrome.exe", "Google Chrome");
        machine.ApplyAgentEvent(T0.AddMinutes(5), ComputerState.DesktopIdle, "chrome.exe", "Google Chrome");

        var snapshot = machine.GetCurrentSnapshot();

        Assert.Equal(ComputerState.DesktopIdle, snapshot.State);
        Assert.Equal(T0.AddMinutes(5), snapshot.Since);
    }

    [Fact]
    public void BuildPayloadJson_StateIsNumber_SinceIsIso8601()
    {
        var snapshot = new LiveStateSnapshot(ComputerState.ActiveApp, "chrome.exe", "Google Chrome", T0);

        var json = LiveStateReporter.BuildPayloadJson(snapshot);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal(2, root.GetProperty("state").GetInt32());
        Assert.Equal("chrome.exe", root.GetProperty("app").GetString());
        Assert.Equal("Google Chrome", root.GetProperty("title").GetString());
        Assert.Equal(T0, root.GetProperty("since").GetDateTimeOffset());
    }

    [Fact]
    public void BuildPayloadJson_IncludesAgentVersion()
    {
        var snapshot = new LiveStateSnapshot(ComputerState.ActiveApp, "chrome.exe", "Google Chrome", T0);

        var json = LiveStateReporter.BuildPayloadJson(snapshot, null, "1.0.1.0");

        using var doc = JsonDocument.Parse(json);
        Assert.Equal("1.0.1.0", doc.RootElement.GetProperty("agent_version").GetString());
    }

    [Fact]
    public void AgentVersion_ReadsFileVersionFromAgentExePath()
    {
        var clock = new FakeClock(T0);
        var machine = CreateMachine(clock);
        string? readPath = null;
        var reporter = CreateReporter(
            machine, clock, new FakeHandler(), new FakeTokenStore(),
            serviceOptions: new ServiceOptions { AgentExePath = @"C:\Program Files\WorkPulse\Agent\WorkPulseAgent.exe" },
            agentVersionReader: path =>
            {
                readPath = path;
                return "1.0.1.0";
            });

        Assert.Equal("1.0.1.0", reporter.AgentVersion);
        Assert.Equal(@"C:\Program Files\WorkPulse\Agent\WorkPulseAgent.exe", readPath);
    }

    [Fact]
    public void AgentVersion_FallsBackToServiceVersion_WhenAgentFileUnreadable()
    {
        var clock = new FakeClock(T0);
        var machine = CreateMachine(clock);
        var reporter = CreateReporter(
            machine, clock, new FakeHandler(), new FakeTokenStore(),
            serviceOptions: new ServiceOptions { AgentExePath = @"C:\tidak-ada\WorkPulseAgent.exe" },
            agentVersionReader: _ => null);

        Assert.False(string.IsNullOrWhiteSpace(reporter.AgentVersion));
        Assert.Equal(LiveStateReporter.ServiceVersion, reporter.AgentVersion);
    }

    [Fact]
    public async Task SendLive_PostsAgentFileVersion()
    {
        var clock = new FakeClock(T0);
        var machine = CreateMachine(clock);
        machine.OnUserLogon(T0);
        machine.ApplyAgentEvent(T0.AddSeconds(2), ComputerState.ActiveApp, "chrome.exe", "Google Chrome");
        var handler = new FakeHandler();
        var reporter = CreateReporter(
            machine, clock, handler, new FakeTokenStore(),
            serviceOptions: new ServiceOptions { AgentExePath = @"C:\Program Files\WorkPulse\Agent\WorkPulseAgent.exe" },
            agentVersionReader: _ => "1.0.1.0");

        var ok = await reporter.SendLiveAsync();

        Assert.True(ok);
        using var doc = JsonDocument.Parse(handler.RequestBodies[0]);
        Assert.Equal("1.0.1.0", doc.RootElement.GetProperty("agent_version").GetString());
    }

    [Fact]
    public async Task SendLive_PostsSnapshot_WithBearer()
    {
        var clock = new FakeClock(T0);
        var machine = CreateMachine(clock);
        machine.OnUserLogon(T0);
        machine.ApplyAgentEvent(T0.AddSeconds(2), ComputerState.ActiveApp, "chrome.exe", "Google Chrome");
        var handler = new FakeHandler();
        var reporter = CreateReporter(machine, clock, handler, new FakeTokenStore());

        var ok = await reporter.SendLiveAsync();

        Assert.True(ok);
        Assert.Single(handler.Requests);
        var request = handler.Requests[0];
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("http://127.0.0.1:5199/live/test-client-1", request.RequestUri!.ToString());
        Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
        Assert.Equal("tok-123", request.Headers.Authorization.Parameter);
        using var doc = JsonDocument.Parse(handler.RequestBodies[0]);
        Assert.Equal(2, doc.RootElement.GetProperty("state").GetInt32());
        Assert.Equal("chrome.exe", doc.RootElement.GetProperty("app").GetString());
    }

    [Fact]
    public async Task SendLive_ReturnsFalse_NoThrow_On401()
    {
        var clock = new FakeClock(T0);
        var machine = CreateMachine(clock);
        var handler = new FakeHandler
        {
            Responder = (_, _) => new HttpResponseMessage(HttpStatusCode.Unauthorized),
        };
        var reporter = CreateReporter(machine, clock, handler, new FakeTokenStore());

        var ok = await reporter.SendLiveAsync();

        Assert.False(ok);
    }

    [Fact]
    public async Task SendLive_ReturnsFalse_NoThrow_OnNetworkError()
    {
        var clock = new FakeClock(T0);
        var machine = CreateMachine(clock);
        var handler = new FakeHandler
        {
            Responder = (_, _) => throw new HttpRequestException("jaringan putus"),
        };
        var reporter = CreateReporter(machine, clock, handler, new FakeTokenStore());

        var ok = await reporter.SendLiveAsync();

        Assert.False(ok);
    }

    [Fact]
    public async Task SendLive_ReturnsFalse_WhenNotConfigured()
    {
        var clock = new FakeClock(T0);
        var machine = CreateMachine(clock);
        var handler = new FakeHandler();
        var uploaderOptions = TestUploaderOptions();
        uploaderOptions.ServerBaseUrl = string.Empty;
        var reporter = CreateReporter(machine, clock, handler, new FakeTokenStore(), uploaderOptions: uploaderOptions);

        var ok = await reporter.SendLiveAsync();

        Assert.False(ok);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task RefreshConfig_AppliesServerInterval()
    {
        var clock = new FakeClock(T0);
        var machine = CreateMachine(clock);
        var handler = new FakeHandler
        {
            Responder = (_, _) => JsonResponse("{\"client_id\":\"test-client-1\",\"live_interval_ms\":5000}"),
        };
        var reporter = CreateReporter(machine, clock, handler, new FakeTokenStore());

        var ok = await reporter.RefreshConfigAsync();

        Assert.True(ok);
        Assert.Equal(5000, reporter.CurrentIntervalMs);
        Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, handler.Requests[0].Method);
        Assert.Equal("http://127.0.0.1:5199/clients/test-client-1/config", handler.Requests[0].RequestUri!.ToString());
        Assert.Equal("Bearer", handler.Requests[0].Headers.Authorization!.Scheme);
    }

    [Theory]
    [InlineData(100)]
    [InlineData(499)]
    [InlineData(60001)]
    [InlineData(999999)]
    public async Task RefreshConfig_IgnoresOutOfRange(int serverMs)
    {
        var clock = new FakeClock(T0);
        var machine = CreateMachine(clock);
        var handler = new FakeHandler
        {
            Responder = (_, _) => JsonResponse($"{{\"live_interval_ms\":{serverMs}}}"),
        };
        var reporter = CreateReporter(machine, clock, handler, new FakeTokenStore());

        var ok = await reporter.RefreshConfigAsync();

        Assert.False(ok);
        Assert.Equal(2000, reporter.CurrentIntervalMs);
    }

    [Fact]
    public async Task RefreshConfig_KeepsLastKnown_WhenServerUnreachable()
    {
        var clock = new FakeClock(T0);
        var machine = CreateMachine(clock);
        var handler = new FakeHandler();
        var reporter = CreateReporter(machine, clock, handler, new FakeTokenStore());

        handler.Responder = (_, _) => JsonResponse("{\"live_interval_ms\":5000}");
        Assert.True(await reporter.RefreshConfigAsync());
        Assert.Equal(5000, reporter.CurrentIntervalMs);

        handler.Responder = (_, _) => throw new HttpRequestException("jaringan putus");
        var ok = await reporter.RefreshConfigAsync();

        Assert.False(ok);
        Assert.Equal(5000, reporter.CurrentIntervalMs);
    }

    [Fact]
    public void DefaultInterval_Is2000_BeforeAnyFetch()
    {
        var clock = new FakeClock(T0);
        var machine = CreateMachine(clock);
        var reporter = CreateReporter(machine, clock, new FakeHandler(), new FakeTokenStore());

        Assert.Equal(2000, reporter.CurrentIntervalMs);
        Assert.True(reporter.IsConfigRefreshDue());
    }

    [Theory]
    [InlineData(100, 500)]
    [InlineData(999999, 60000)]
    public void Constructor_ClampsConfiguredDefault(int configured, int expected)
    {
        var clock = new FakeClock(T0);
        var machine = CreateMachine(clock);
        var reporter = CreateReporter(machine, clock, new FakeHandler(), new FakeTokenStore(),
            liveOptions: new LiveStateOptions { DefaultIntervalMs = configured });

        Assert.Equal(expected, reporter.CurrentIntervalMs);
    }

    [Fact]
    public async Task SendCycle_RefreshesConfigWhenDue_AndUsesNewIntervalAsDelay()
    {
        var clock = new FakeClock(T0);
        var machine = CreateMachine(clock);
        var handler = new FakeHandler
        {
            Responder = (request, _) => request.Method == HttpMethod.Get
                ? JsonResponse("{\"live_interval_ms\":5000}")
                : new HttpResponseMessage(HttpStatusCode.OK),
        };
        var reporter = CreateReporter(machine, clock, handler, new FakeTokenStore());

        var delay = await reporter.SendCycleAsync();

        Assert.Equal(TimeSpan.FromMilliseconds(5000), delay);
        Assert.Equal(5000, reporter.CurrentIntervalMs);
        Assert.Single(handler.Requests, r => r.Method == HttpMethod.Get);
        Assert.Single(handler.Requests, r => r.Method == HttpMethod.Post);

        // 10 detik kemudian: config belum waktunya diambil ulang (30 detik).
        clock.Now = T0.AddSeconds(10);
        await reporter.SendCycleAsync();
        Assert.Single(handler.Requests, r => r.Method == HttpMethod.Get);
        Assert.Equal(2, handler.Requests.Count(r => r.Method == HttpMethod.Post));

        // 31 detik sejak fetch pertama: ambil ulang.
        clock.Now = T0.AddSeconds(31);
        await reporter.SendCycleAsync();
        Assert.Equal(2, handler.Requests.Count(r => r.Method == HttpMethod.Get));
    }

    [Fact]
    public async Task Worker_ExitsImmediately_WhenNotWindows()
    {
        var clock = new FakeClock(T0);
        var machine = CreateMachine(clock);
        var handler = new FakeHandler();
        var reporter = CreateReporter(machine, clock, handler, new FakeTokenStore());
        var worker = new LiveStateWorker(
            Options.Create(new LiveStateOptions()),
            reporter,
            NullLogger<LiveStateWorker>.Instance,
            platformCheck: () => false);

        await worker.StartAsync(CancellationToken.None);
        await worker.StopAsync(CancellationToken.None);

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Worker_ExitsImmediately_WhenDisabled()
    {
        var clock = new FakeClock(T0);
        var machine = CreateMachine(clock);
        var handler = new FakeHandler();
        var reporter = CreateReporter(machine, clock, handler, new FakeTokenStore());
        var worker = new LiveStateWorker(
            Options.Create(new LiveStateOptions { Enabled = false }),
            reporter,
            NullLogger<LiveStateWorker>.Instance,
            platformCheck: () => true);

        await worker.StartAsync(CancellationToken.None);
        await worker.StopAsync(CancellationToken.None);

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Worker_Loop_SendsLiveState()
    {
        var clock = new FakeClock(T0);
        var machine = CreateMachine(clock);
        var handler = new FakeHandler
        {
            Responder = (request, _) => request.Method == HttpMethod.Get
                ? JsonResponse("{\"live_interval_ms\":2000}")
                : new HttpResponseMessage(HttpStatusCode.OK),
        };
        var reporter = CreateReporter(machine, clock, handler, new FakeTokenStore());
        var worker = new LiveStateWorker(
            Options.Create(new LiveStateOptions()),
            reporter,
            NullLogger<LiveStateWorker>.Instance,
            platformCheck: () => true);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (handler.Requests.Count(r => r.Method == HttpMethod.Post) < 1 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(100);
            }

            Assert.True(handler.Requests.Any(r => r.Method == HttpMethod.Post), "Worker tidak mengirim POST /live dalam 30 detik.");
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }
}
