using System.Net;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using WorkPulse.Core.Domain;
using WorkPulse.Core.Privacy;
using WorkPulse.Service.Configuration;
using WorkPulse.Service.LiveState;
using WorkPulse.Service.Uploader;
using Xunit;

namespace WorkPulse.Service.Tests;

/// <summary>
/// Tes penegakan exclusion di StateMachine + penyaluran daftar via
/// LiveStateReporter (Fase 5.1, keputusan 0.3).
/// </summary>
public sealed class ExclusionTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 28, 8, 0, 0, TimeSpan.FromHours(7));

    private static WorkPulse.Service.StateMachine CreateMachine(
        MockJsonLStateWriter writer, FakeClock clock, ExclusionFilter? filter = null)
    {
        var machine = new WorkPulse.Service.StateMachine(
            writer, clock, NullLogger<WorkPulse.Service.StateMachine>.Instance, filter);
        machine.StartBootLoginScreen();
        machine.OnUserLogon(T0);
        return machine;
    }

    private static void OpenChromeInterval(WorkPulse.Service.StateMachine machine)
    {
        machine.ApplyAgentEvent(T0.AddMinutes(1), ComputerState.ActiveApp, "chrome.exe", "Google Chrome");
    }

    [Fact]
    public void ExcludedApp_ClosesPreviousInterval_WritesNothingForExcluded()
    {
        var writer = new MockJsonLStateWriter();
        var clock = new FakeClock(T0);
        var machine = CreateMachine(writer, clock);
        OpenChromeInterval(machine);

        var result = machine.ApplyAgentEvent(
            T0.AddMinutes(5), ComputerState.ActiveApp, "WhatsApp.exe", "WhatsApp");

        Assert.False(result.Applied);
        Assert.Equal("excluded", result.IgnoreReason);
        Assert.Equal("ignored_excluded", result.ErrorCode);

        // Interval chrome sebelumnya ditutup; TIDAK ADA baris WhatsApp.
        var transitions = writer.Transitions;
        Assert.Equal(2, transitions.Count);
        Assert.Equal("chrome.exe", transitions[1].App);
        Assert.Equal(T0.AddMinutes(1), transitions[1].Start);
        Assert.Equal(T0.AddMinutes(5), transitions[1].End);
        Assert.DoesNotContain(transitions, t => t.App == "WhatsApp.exe");

        // Snapshot live kosong (tidak ada interval yang terbuka).
        var snapshot = machine.GetCurrentSnapshot();
        Assert.Equal(ComputerState.ActiveApp, snapshot.State);
        Assert.Equal("", snapshot.App);
        Assert.Equal("", snapshot.Title);
        Assert.Equal(T0.AddMinutes(5), snapshot.Since);
    }

    [Fact]
    public void ExcludedApp_AlreadyExcluded_UpdatesStateOnly_NoWrite()
    {
        var writer = new MockJsonLStateWriter();
        var clock = new FakeClock(T0);
        var machine = CreateMachine(writer, clock);
        OpenChromeInterval(machine);
        machine.ApplyAgentEvent(T0.AddMinutes(5), ComputerState.ActiveApp, "WhatsApp.exe", "WhatsApp");

        var countBefore = writer.Transitions.Count;
        var result = machine.ApplyAgentEvent(
            T0.AddMinutes(7), ComputerState.DesktopIdle, "Telegram.exe", "Telegram");

        Assert.False(result.Applied);
        Assert.Equal("ignored_excluded", result.ErrorCode);
        Assert.Equal(countBefore, writer.Transitions.Count);

        // State/start diperbarui, tetap excluded (snapshot kosong).
        Assert.Equal(ComputerState.DesktopIdle, machine.GetCurrentStateForTest());
        Assert.Equal(T0.AddMinutes(7), machine.GetStateStartForTest());
        var snapshot = machine.GetCurrentSnapshot();
        Assert.Equal("", snapshot.App);
        Assert.Equal("", snapshot.Title);
    }

    [Fact]
    public void NonExcludedAfterExcluded_OpensNewInterval_WithoutDoubleClose()
    {
        var writer = new MockJsonLStateWriter();
        var clock = new FakeClock(T0);
        var machine = CreateMachine(writer, clock);
        OpenChromeInterval(machine);
        machine.ApplyAgentEvent(T0.AddMinutes(5), ComputerState.ActiveApp, "WhatsApp.exe", "WhatsApp");

        // Keluar dari excluded: interval baru dibuka TANPA CloseCurrent.
        var result = machine.ApplyAgentEvent(
            T0.AddMinutes(10), ComputerState.ActiveApp, "chrome.exe", "Google Chrome");
        Assert.True(result.Applied);
        Assert.Equal(2, writer.Transitions.Count); // belum ada baris baru
        Assert.Equal(T0.AddMinutes(10), machine.GetStateStartForTest());

        // Interval berikutnya menutup tepat di 10 menit — celah excluded
        // (5–10 menit) tidak menghasilkan baris apa pun.
        machine.ApplyAgentEvent(T0.AddMinutes(12), ComputerState.ActiveApp, "notepad.exe", "Notepad");
        var transitions = writer.Transitions;
        Assert.Equal(3, transitions.Count);
        Assert.Equal("chrome.exe", transitions[2].App);
        Assert.Equal(T0.AddMinutes(10), transitions[2].Start);
        Assert.Equal(T0.AddMinutes(12), transitions[2].End);
    }

    [Fact]
    public void SplitOpenIntervalIfStale_SkippedWhenExcluded()
    {
        var writer = new MockJsonLStateWriter();
        var clock = new FakeClock(T0);
        var machine = CreateMachine(writer, clock);
        OpenChromeInterval(machine);
        machine.ApplyAgentEvent(T0.AddMinutes(5), ComputerState.ActiveApp, "WhatsApp.exe", "WhatsApp");

        clock.Now = T0.AddMinutes(25);
        Assert.False(machine.SplitOpenIntervalIfStale(TimeSpan.FromMinutes(15)));
        Assert.Equal(2, writer.Transitions.Count);
        Assert.Equal("", machine.GetCurrentSnapshot().App);
    }

    [Fact]
    public void ExcludedTitle_MatchesWordBoundary_NotSubstring()
    {
        var writer = new MockJsonLStateWriter();
        var clock = new FakeClock(T0);
        var machine = CreateMachine(writer, clock);
        OpenChromeInterval(machine);

        // Judul tab bank di Chrome -> excluded (aturan title).
        var bank = machine.ApplyAgentEvent(
            T0.AddMinutes(5), ComputerState.ActiveApp, "chrome.exe", "BRI - Internet Banking");
        Assert.False(bank.Applied);
        Assert.Equal("ignored_excluded", bank.ErrorCode);

        // "Bridge" bukan "BRI" -> tidak excluded, interval baru dibuka.
        var bridge = machine.ApplyAgentEvent(
            T0.AddMinutes(6), ComputerState.ActiveApp, "chrome.exe", "Bridge");
        Assert.True(bridge.Applied);
        Assert.Equal("chrome.exe", machine.GetCurrentSnapshot().App);
        Assert.Equal("Bridge", machine.GetCurrentSnapshot().Title);
    }

    [Fact]
    public async Task ShutdownWhileExcluded_WritesOnlyMarker()
    {
        var writer = new MockJsonLStateWriter();
        var clock = new FakeClock(T0);
        var machine = CreateMachine(writer, clock);
        OpenChromeInterval(machine);
        machine.ApplyAgentEvent(T0.AddMinutes(5), ComputerState.ActiveApp, "WhatsApp.exe", "WhatsApp");

        await machine.OnSystemShutdownAsync(T0.AddMinutes(10));

        var transitions = writer.Transitions;
        Assert.Equal(3, transitions.Count);
        Assert.Equal(ComputerState.Shutdown, transitions[2].State);
        Assert.Equal(0, transitions[2].Dur);
        // Interval terakhir sebelum shutdown adalah chrome (ditutup saat
        // masuk excluded); TIDAK ADA baris interval excluded (app kosong).
        Assert.Equal("chrome.exe", transitions[1].App);
        Assert.DoesNotContain(transitions, t => t.App == "");
    }

    [Fact]
    public void ExcludedEvent_StaleTimestamp_EntersExcludedWithoutMovingStartBackwards()
    {
        var writer = new MockJsonLStateWriter();
        var clock = new FakeClock(T0);
        var machine = CreateMachine(writer, clock);
        OpenChromeInterval(machine);
        machine.ApplyAgentEvent(T0.AddMinutes(5), ComputerState.ActiveApp, "chrome.exe", "YouTube");

        // Event excluded dengan timestamp basi (lebih awal dari _stateStart):
        // masuk mode excluded, _stateStart TIDAK mundur.
        var result = machine.ApplyAgentEvent(
            T0.AddMinutes(3), ComputerState.ActiveApp, "WhatsApp.exe", "WhatsApp");
        Assert.False(result.Applied);
        Assert.Equal("ignored_excluded", result.ErrorCode);
        Assert.Equal(T0.AddMinutes(5), machine.GetStateStartForTest());

        // Keluar dari excluded di waktu yang valid.
        var back = machine.ApplyAgentEvent(
            T0.AddMinutes(6), ComputerState.ActiveApp, "chrome.exe", "Google Chrome");
        Assert.True(back.Applied);
        Assert.Equal(T0.AddMinutes(6), machine.GetStateStartForTest());
        Assert.Equal(2, writer.Transitions.Count);
    }

    [Fact]
    public void CloseOpenInterval_WhenExcluded_WritesNothing()
    {
        var writer = new MockJsonLStateWriter();
        var clock = new FakeClock(T0);
        var machine = CreateMachine(writer, clock);
        OpenChromeInterval(machine);
        machine.ApplyAgentEvent(T0.AddMinutes(5), ComputerState.ActiveApp, "WhatsApp.exe", "WhatsApp");

        machine.CloseOpenInterval(T0.AddMinutes(10));

        Assert.Equal(2, writer.Transitions.Count);
        Assert.DoesNotContain(writer.Transitions, t => t.App == "WhatsApp.exe");
    }

    [Fact]
    public void LockedGuard_StillFirst_ExcludedEventWhileLockedIgnoredAsLocked()
    {
        var writer = new MockJsonLStateWriter();
        var clock = new FakeClock(T0);
        var machine = CreateMachine(writer, clock);
        OpenChromeInterval(machine);
        machine.OnScreenLocked(T0.AddMinutes(5));

        var result = machine.ApplyAgentEvent(
            T0.AddMinutes(6), ComputerState.ActiveApp, "WhatsApp.exe", "WhatsApp");
        Assert.False(result.Applied);
        Assert.Equal("ignored_locked", result.ErrorCode);
    }

    // ---------- LiveStateReporter: penyaluran daftar dari GetConfig ----------

    private sealed class FakeTokenStore : ITokenStore
    {
        public string? Token { get; set; } = "tok-123";
        public string? ReadToken() => Token;
        public void WriteToken(string token) => Token = token;
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        public string Json { get; set; } = "{}";
        public List<string> RequestPaths { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestPaths.Add(request.RequestUri?.AbsolutePath ?? "");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Json, Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = new();
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null!;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Messages.Add(formatter(state, exception));
        }
    }

    private static LiveStateReporter CreateReporter(
        FakeHandler handler, ExclusionFilter filter, ILogger<LiveStateReporter>? logger = null)
    {
        var clock = new FakeClock(T0);
        var machine = new WorkPulse.Service.StateMachine(
            new MockJsonLStateWriter(), clock, NullLogger<WorkPulse.Service.StateMachine>.Instance);
        return new LiveStateReporter(
            machine,
            filter,
            Options.Create(new UploaderOptions
            {
                Enabled = true,
                ServerBaseUrl = "http://127.0.0.1:5199",
                ClientId = "test-client-1",
            }),
            Options.Create(new LiveStateOptions()),
            new FakeTokenStore(),
            new HttpClient(handler),
            clock,
            logger ?? NullLogger<LiveStateReporter>.Instance);
    }

    [Fact]
    public void TryParseExclusions_Valid_ReturnsRules()
    {
        const string body = """{"client_id":"c1","live_interval_ms":2000,"exclusions":[{"kind":"process","pattern":"notepad.exe"},{"kind":"title","pattern":"BRI"}]}""";
        Assert.True(LiveStateReporter.TryParseExclusions(body, out var rules));
        Assert.NotNull(rules);
        Assert.Equal(2, rules!.Count);
        Assert.Equal(new ExclusionRule("process", "notepad.exe"), rules[0]);
        Assert.Equal(new ExclusionRule("title", "BRI"), rules[1]);
    }

    [Theory]
    [InlineData("""{"live_interval_ms":2000}""")] // field absen
    [InlineData("""{"live_interval_ms":2000,"exclusions":"not-an-array"}""")] // bukan array
    [InlineData("""{"live_interval_ms":2000,"exclusions":[{"kind":"bogus","pattern":"x"}]}""")] // nol aturan valid
    [InlineData("bukan json")]
    public void TryParseExclusions_Invalid_ReturnsFalse(string body)
    {
        Assert.False(LiveStateReporter.TryParseExclusions(body, out var rules));
        Assert.Null(rules);
    }

    [Fact]
    public async Task RefreshConfigAsync_UpdatesFilter_LogsRuleCountWithoutPatterns()
    {
        var filter = new ExclusionFilter();
        var logger = new CapturingLogger<LiveStateReporter>();
        var handler = new FakeHandler
        {
            Json = """{"client_id":"test-client-1","live_interval_ms":2000,"source":"default","exclusions":[{"kind":"process","pattern":"notepad.exe"},{"kind":"title","pattern":"Bank Rahasia"}]}""",
        };
        var reporter = CreateReporter(handler, filter, logger);

        Assert.True(await reporter.RefreshConfigAsync());

        Assert.Equal(2, filter.Rules.Count);
        Assert.Contains(filter.Rules, r => r.Pattern == "notepad.exe");
        // Log Info berisi JUMLAH rule, TANPA pola (judul/nama tidak boleh bocor).
        Assert.Contains(logger.Messages, m => m.Contains("daftar pengecualian diperbarui") && m.Contains("2 aturan"));
        Assert.DoesNotContain(logger.Messages, m => m.Contains("Bank Rahasia") || m.Contains("notepad.exe"));
    }

    [Fact]
    public async Task RefreshConfigAsync_SameExclusions_NoDuplicateUpdateLog()
    {
        var filter = new ExclusionFilter();
        var logger = new CapturingLogger<LiveStateReporter>();
        var handler = new FakeHandler
        {
            Json = """{"live_interval_ms":2000,"exclusions":[{"kind":"process","pattern":"notepad.exe"}]}""",
        };
        var reporter = CreateReporter(handler, filter, logger);

        await reporter.RefreshConfigAsync();
        await reporter.RefreshConfigAsync();

        Assert.Single(logger.Messages, m => m.Contains("daftar pengecualian diperbarui"));
    }

    [Fact]
    public async Task RefreshConfigAsync_AbsentExclusions_KeepsOldList()
    {
        var filter = new ExclusionFilter(new[] { new ExclusionRule("process", "notepad.exe") });
        var logger = new CapturingLogger<LiveStateReporter>();
        var handler = new FakeHandler { Json = """{"live_interval_ms":2000,"source":"default"}""" };
        var reporter = CreateReporter(handler, filter, logger);

        Assert.True(await reporter.RefreshConfigAsync());

        Assert.Single(filter.Rules);
        Assert.Equal(new ExclusionRule("process", "notepad.exe"), filter.Rules[0]);
        Assert.Contains(logger.Messages, m => m.Contains("exclusions") && m.Contains("dipertahankan"));
    }

    [Fact]
    public async Task RefreshConfigAsync_InvalidExclusions_KeepsOldList()
    {
        var filter = new ExclusionFilter(new[] { new ExclusionRule("process", "notepad.exe") });
        var handler = new FakeHandler
        {
            Json = """{"live_interval_ms":2000,"exclusions":[{"kind":"bogus","pattern":"x"}]}""",
        };
        var reporter = CreateReporter(handler, filter);

        Assert.True(await reporter.RefreshConfigAsync());

        Assert.Single(filter.Rules);
        Assert.Equal(new ExclusionRule("process", "notepad.exe"), filter.Rules[0]);
    }
}
