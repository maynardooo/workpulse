using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System;
using System.IO;
using System.Threading.Tasks;
using WorkPulse.Core.Collection;
using WorkPulse.Core.Domain;
using WorkPulse.Core.Storage;
using WorkPulse.Service;
using WorkPulse.Service.Agent;
using WorkPulse.Service.Configuration;
using WorkPulse.Service.IPC;
using WorkPulse.Service.Session;
using WorkPulse.Service.Uploader;
using Xunit;

namespace WorkPulse.Service.Tests;

/// <summary>
/// Pengujian <see cref="WorkPulseWorker"/>: retry watchdog saat Unlock, dan
/// refresh token saat watchdog me-restart Agent. Dijalankan di Linux juga
/// (semua dependensi di-fake; StateMachine + ShutdownEventLogFallback asli).
/// </summary>
public sealed class WorkPulseWorkerTests
{
    // ---------- fakes ----------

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

    private sealed class ListLogger<T> : ILogger<T>
    {
        public sealed record Entry(LogLevel Level, string Message);
        public List<Entry> Entries { get; } = new();
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Entries.Add(new Entry(logLevel, formatter(state, exception)));
        }
    }

    private sealed class FakeSessionTracker : ISessionTracker
    {
        public event EventHandler<SessionChangeEventArgs>? SessionChanged;
        public TaskCompletionSource<bool> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public SessionInfo? SessionToReturn { get; set; }
        public List<SessionInfo> ActiveSessions { get; } = new();

        public Task StartAsync(CancellationToken cancellationToken = default)
        {
            Started.TrySetResult(true);
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<SessionInfo>> GetActiveConsoleSessionsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<SessionInfo>>(ActiveSessions);

        public Task<SessionInfo?> GetSessionAsync(int sessionId, CancellationToken cancellationToken = default)
            => Task.FromResult(SessionToReturn?.SessionId == sessionId ? SessionToReturn : null);

        public int GetActiveConsoleSessionId() => SessionToReturn?.SessionId ?? -1;
        public nint GetUserToken(int sessionId) => SessionToReturn?.UserToken ?? nint.Zero;
        public bool IsRunning => true;
        public DateTime GetSessionTime(int sessionId) => DateTime.UtcNow;
        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public void Raise(SessionChangeReason reason, int sessionId)
            => SessionChanged?.Invoke(this, SessionChangeEventArgs.Create(sessionId, reason));
    }

    private sealed class FakePipeServer : IPipeServer
    {
        public string PipeName => "WorkPulse.Agent.Test";
        public Task RunAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void EnsurePipeForSession(string sessionId, string userSid)
        {
        }

        public void RemovePipeForSession(string sessionId)
        {
        }

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeLauncher : IAgentLauncher
    {
        public int NextPid { get; set; } = 1000;
        public List<SessionInfo> LaunchedSessions { get; } = new();

        public Task<AgentProcessInfo> LaunchAgentAsync(SessionInfo sessionInfo, CancellationToken cancellationToken = default)
        {
            LaunchedSessions.Add(sessionInfo);
            var pid = NextPid++;
            return Task.FromResult(AgentProcessInfo.Create(
                pid, sessionInfo.SessionId, sessionInfo.UserSid,
                new SafeProcessHandle()));
        }

        public Task<bool> StopAgentAsync(AgentProcessInfo processInfo, CancellationToken cancellationToken = default)
        {
            processInfo.HasExited = true;
            return Task.FromResult(true);
        }

        public bool IsProcessAlive(AgentProcessInfo processInfo) => !processInfo.HasExited;
    }

    private sealed class RecordingWatchdog : IAgentWatchdog
    {
        public int CheckCount { get; private set; }
        public bool IsRunning => true;

        public Task RegisterAsync(AgentProcessInfo processInfo, SessionInfo sessionInfo, Func<SessionInfo, CancellationToken, Task<AgentProcessInfo>> launchFunc, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task UnregisterAsync(int processId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task CheckAndRestartAsync(CancellationToken cancellationToken = default)
        {
            CheckCount++;
            return Task.CompletedTask;
        }

        public Task UpdateHeartbeatAsync(string sessionId, DateTimeOffset receivedAt, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public DateTimeOffset? GetLastHeartbeat(int processId) => null;

        public IReadOnlyDictionary<int, AgentProcessInfo> GetTrackedProcesses()
            => new Dictionary<int, AgentProcessInfo>();
    }

    private sealed class CapturingWatchdog : IAgentWatchdog
    {
        public Func<SessionInfo, CancellationToken, Task<AgentProcessInfo>>? LaunchFunc { get; private set; }
        public bool IsRunning => true;

        public Task RegisterAsync(AgentProcessInfo processInfo, SessionInfo sessionInfo, Func<SessionInfo, CancellationToken, Task<AgentProcessInfo>> launchFunc, CancellationToken cancellationToken = default)
        {
            LaunchFunc = launchFunc;
            return Task.CompletedTask;
        }

        public Task UnregisterAsync(int processId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task CheckAndRestartAsync(CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task UpdateHeartbeatAsync(string sessionId, DateTimeOffset receivedAt, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public DateTimeOffset? GetLastHeartbeat(int processId) => null;

        public IReadOnlyDictionary<int, AgentProcessInfo> GetTrackedProcesses()
            => new Dictionary<int, AgentProcessInfo>();
    }

    // ---------- helpers ----------

    private static SessionInfo TestSession(int sessionId, nint userToken) => SessionInfo.Create(
        sessionId, "S-1-5-21-1000-1000-1000-1000", "TEST\\dell", SessionState.Active,
        isConsole: true, DateTime.UtcNow, userToken);

    private static (StateMachine Machine, ShutdownEventLogFallback Fallback) CreateStateDeps(
        DateTimeOffset? stateStart = null)
    {
        var writer = new MockJsonLStateWriter();
        var clock = new FakeClock(stateStart ?? DateTimeOffset.UtcNow);
        var machine = new StateMachine(writer, clock, NullLogger<StateMachine>.Instance);
#pragma warning disable CA1416 // ShutdownEventLogFallback is Windows-only; test ini hanya memakai jalur yang platform-agnostic.
        var fallback = new ShutdownEventLogFallback(
            writer, NullLogger<ShutdownEventLogFallback>.Instance, _ => null);
#pragma warning restore CA1416
        return (machine, fallback);
    }

    private static WorkPulseWorker CreateWorker(
        FakeSessionTracker tracker, IAgentLauncher launcher, IAgentWatchdog watchdog,
        ILogger<WorkPulseWorker>? logger = null)
    {
        return CreateWorkerWithMachine(tracker, launcher, watchdog, logger: logger).Worker;
    }

    private static (WorkPulseWorker Worker, StateMachine Machine) CreateWorkerWithMachine(
        FakeSessionTracker tracker, IAgentLauncher launcher, IAgentWatchdog watchdog,
        ServiceOptions? serviceOptions = null, ILogger<WorkPulseWorker>? logger = null,
        DateTimeOffset? stateStart = null)
    {
        var (machine, fallback) = CreateStateDeps(stateStart);
        var worker = new WorkPulseWorker(
            tracker, launcher, watchdog, new FakePipeServer(), machine, fallback, new JsonlTailReader(),
            // Isolasi OS: tanpa ini tes berlangganan SystemEvents asli dan
            // membaca Event Log runner Windows (hasil bergantung lingkungan).
            Options.Create(ForceOsIsolation(serviceOptions)), logger ?? NullLogger<WorkPulseWorker>.Instance);
        return (worker, machine);
    }

    // Isolasi OS tidak boleh hilang hanya karena pemanggil mengisi options:
    // tanpa ini tes berikutnya yang StartAsync menghidupkan lagi langganan
    // SystemEvents + pembacaan Event Log runner (flaky lingkungan).
    private static ServiceOptions ForceOsIsolation(ServiceOptions? options)
    {
        var result = options ?? new ServiceOptions();
        result.DisableOsEventSourcesForTests = true;
        return result;
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
                return true;
            await Task.Delay(50);
        }

        return condition();
    }

    // ---------- tests ----------

    /// <summary>
    /// Unlock memicu pengecekan watchdog (best-effort) sebelum state machine
    /// di-update — memberi kesempatan restart lebih awal saat sesi dibuka.
    /// </summary>
    [Fact]
    public async Task Unlock_TriggersWatchdogCheck()
    {
        var tracker = new FakeSessionTracker();
        var watchdog = new RecordingWatchdog();
        var worker = CreateWorker(tracker, new FakeLauncher(), watchdog);

        using var cts = new CancellationTokenSource();
        await worker.StartAsync(cts.Token);
        Assert.True(await Task.WhenAny(tracker.Started.Task, Task.Delay(30000)) == tracker.Started.Task);

        // Tunggu reconcile awal selesai (ia memanggil CheckAndRestartAsync
        // sekali); catat hitungannya agar test membuktikan Unlock menambahkannya.
        // Sinyal, bukan Delay tetap: Delay bisa menangkap 'before' sebelum
        // reconcile sehingga kenaikan reconcile sendiri meloloskan tes vakum.
        Assert.True(await WaitUntilAsync(() => watchdog.CheckCount >= 1, TimeSpan.FromSeconds(30)));
        var before = watchdog.CheckCount;

        tracker.Raise(SessionChangeReason.Unlock, 2);

        Assert.True(await WaitUntilAsync(() => watchdog.CheckCount > before, TimeSpan.FromSeconds(30)));
        var stopTask = worker.StopAsync(CancellationToken.None);
        Assert.True(await Task.WhenAny(stopTask, Task.Delay(30000)) == stopTask);
    }

    /// <summary>
    /// Watchdog me-restart Agent dengan token user SEGAR (di-query ulang dari
    /// tracker), bukan token dari SessionInfo yang ditangkap saat registrasi.
    /// Token tangkapan sudah mati karena SessionTracker menutup handle token
    /// lama tiap enumerasi 30 detik — retry dengan token itu selalu gagal
    /// DuplicateTokenEx Win32 Error 6 (insiden Dell 2026-12-24).
    ///
    /// H-T2: tes ini dulu lolos vakum di Linux (early return bila bukan
    /// Windows) karena <c>PipeServerManager.IsValidUserSid</c> selalu false
    /// di luar Windows (SecurityIdentifier melempar) sehingga Logon tidak
    /// pernah meluncurkan Agent. Sekarang IsValidUserSid memvalidasi format
    /// SID di luar Windows, jadi jalur penuh (Logon → launch → registrasi →
    /// mati → Unlock → restart token segar) benar-benar jalan di viculus.
    /// </summary>
    [Fact]
    public async Task WatchdogRestart_UsesFreshSessionToken()
    {
        var tracker = new FakeSessionTracker();
        var launcher = new FakeLauncher();
        var restartPolicy = Options.Create(new RestartPolicyOptions
        {
            BaseDelaySeconds = 0,
            MaxDelaySeconds = 0,
            MaxAttemptsPerHour = 5,
            CooldownAfterCapSeconds = 900
        });
        var watchdog = new AgentWatchdog(
            restartPolicy,
            Options.Create(new WatchdogOptions { Enabled = true }),
            Options.Create(new HeartbeatOptions { IntervalSeconds = 15, TimeoutSeconds = 45 }),
            launcher,
            NullLogger<AgentWatchdog>.Instance);
        var workerLogger = new ListLogger<WorkPulseWorker>();
        var worker = CreateWorker(tracker, launcher, watchdog, workerLogger);

        // Sesi awal dengan token 111; Logon → launch + registrasi watchdog.
        var stale = TestSession(2, (nint)111);
        tracker.SessionToReturn = stale;
        using var cts = new CancellationTokenSource();
        await worker.StartAsync(cts.Token);
        Assert.True(await Task.WhenAny(tracker.Started.Task, Task.Delay(30000)) == tracker.Started.Task);

        // Laporkan sesi sebagai aktif SEBELUM event Logon: bila ReconcileAsync
        // berjalan kapan pun sesudah ini, sesi 2 tidak pernah dianggap tidak
        // aktif (sebelumnya ActiveSessions baru diisi setelah launch, sehingga
        // reconcile sempat menghentikan Agent yang baru diluncurkan).
        tracker.ActiveSessions.Add(stale);

        tracker.Raise(SessionChangeReason.Logon, 2);
        if (!await WaitUntilAsync(() => launcher.LaunchedSessions.Count >= 1, TimeSpan.FromSeconds(30)))
        {
            var logs = string.Join("\n", workerLogger.Entries.Select(e => $"{e.Level}: {e.Message}"));
            Assert.Fail($"Logon tidak meluncurkan Agent. Log worker:\n{logs}");
        }

        Assert.Equal((nint)111, launcher.LaunchedSessions[0].UserToken);

        // Token dirotasi tracker (seperti enumerasi 30 detik): sesi yang sama,
        // token baru 222. Agent lalu mati.
        var fresh = TestSession(2, (nint)222);
        tracker.SessionToReturn = fresh;
        tracker.ActiveSessions.Add(fresh);
        watchdog.GetTrackedProcesses().Values.Single().HasExited = true;

        // Unlock memicu watchdog check → restart harus pakai token 222, bukan 111.
        tracker.Raise(SessionChangeReason.Unlock, 2);
        Assert.True(await WaitUntilAsync(() => launcher.LaunchedSessions.Count >= 2, TimeSpan.FromSeconds(30)));
        Assert.Equal((nint)222, launcher.LaunchedSessions[1].UserToken);

        var stopTask = worker.StopAsync(CancellationToken.None);
        Assert.True(await Task.WhenAny(stopTask, Task.Delay(30000)) == stopTask);
    }

    /// <summary>
    /// Refresh token (logika inti perbaikan): LaunchAgentWithFreshSessionAsync
    /// memakai SessionInfo yang di-query ulang dari tracker (token segar),
    /// bukan yang ditangkap saat registrasi. Dijalankan di Linux (tidak
    /// menyentuh IsValidUserSid yang hanya jalan di Windows).
    /// </summary>
    [Fact]
    public async Task LaunchAgentWithFreshSession_UsesFreshToken()
    {
        var tracker = new FakeSessionTracker();
        var launcher = new FakeLauncher();
        var worker = CreateWorker(tracker, launcher, new RecordingWatchdog());

        var fresh = TestSession(2, (nint)222);
        tracker.SessionToReturn = fresh;

        var info = await worker.LaunchAgentWithFreshSessionAsync(2, CancellationToken.None);

        Assert.Single(launcher.LaunchedSessions);
        Assert.Equal((nint)222, launcher.LaunchedSessions[0].UserToken);
        Assert.Equal(1000, info.ProcessId);
        Assert.Equal(2, info.SessionId);
    }

    /// <summary>
    /// Wiring refresh token (H-T2): func yang didaftarkan WorkPulseWorker ke
    /// watchdog HARUS me-query ulang sesi dari tracker — bukan memakai
    /// SessionInfo tangkapan saat registrasi. Tes memanggil func hasil
    /// registrasi dengan sesi BASI (token 111) padahal tracker sudah
    /// mengembalikan sesi segar (token 222): bila wiring benar, peluncuran
    /// memakai 222. Bila wiring regresi ke tangkapan basi, tes ini GAGAL
    /// (111) — inilah yang membedakannya dari tes metode
    /// LaunchAgentWithFreshSession di atas, dan yang membuat tes ini bisa
    /// jalan di Linux (tanpa menunggu restart watchdog sungguhan).
    /// </summary>
    [Fact]
    public async Task WatchdogRegisteredLaunchFunc_RequeriesFreshSession()
    {
        var tracker = new FakeSessionTracker();
        var launcher = new FakeLauncher();
        var watchdog = new CapturingWatchdog();
        var worker = CreateWorker(tracker, launcher, watchdog);

        var stale = TestSession(2, (nint)111);
        tracker.SessionToReturn = stale;
        using var cts = new CancellationTokenSource();
        await worker.StartAsync(cts.Token);
        Assert.True(await Task.WhenAny(tracker.Started.Task, Task.Delay(30000)) == tracker.Started.Task);

        tracker.Raise(SessionChangeReason.Logon, 2);
        Assert.True(await WaitUntilAsync(() => launcher.LaunchedSessions.Count >= 1, TimeSpan.FromSeconds(30)));
        Assert.Equal((nint)111, launcher.LaunchedSessions[0].UserToken);

        // Token dirotasi tracker; func hasil registrasi dipanggil langsung
        // dengan sesi BASI yang ditangkap saat registrasi.
        var fresh = TestSession(2, (nint)222);
        tracker.SessionToReturn = fresh;
        Assert.NotNull(watchdog.LaunchFunc);
        var relaunched = await watchdog.LaunchFunc!(stale, CancellationToken.None);

        Assert.Equal(2, launcher.LaunchedSessions.Count);
        Assert.Equal((nint)222, launcher.LaunchedSessions[1].UserToken);
        Assert.Equal(2, relaunched.SessionId);

        var stopTask = worker.StopAsync(CancellationToken.None);
        Assert.True(await Task.WhenAny(stopTask, Task.Delay(30000)) == stopTask);
    }

    // ---------- ResolveFallbackAfterTime (perbaikan 2b) ----------

    /// <summary>
    /// Batas waktu fallback harus akhir record JSONL terakhir, bukan waktu
    /// start Service (_stateStart) — nilai lama membuat query Event Log
    /// mencari shutdown setelah Service start dan tidak pernah cocok.
    /// </summary>
    [Fact]
    public async Task ResolveFallbackAfterTime_ReturnsLastJsonlEnd_WhenFileExists()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wpfb-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var expectedEnd = new DateTimeOffset(2026, 12, 25, 15, 30, 0, TimeSpan.FromHours(7));
            using (var jsonl = new JsonLStateWriter(dir))
            {
                await jsonl.WriteTransitionAsync(StateTransition.Create(
                    new DateTimeOffset(2026, 12, 25, 15, 0, 0, TimeSpan.FromHours(7)),
                    expectedEnd, ComputerState.ActiveApp, "chrome.exe", "A"));
            }

            // Assert antara (CI #2 melaporkan kegagalan di tes ini tanpa baris
            // yang bisa dijelaskan dari kode): bila gagal lagi, kegagalan harus
            // menunjuk langkah persisnya — file ada dan berisi satu baris,
            // lalu pembaca ekor sendiri menemukan akhir record — sebelum
            // hasil akhir ResolveFallbackAfterTime diuji.
            var jsonlPath = Path.Combine(dir, "activity_2026-12-25.jsonl");
            Assert.True(File.Exists(jsonlPath), $"File JSONL tidak ada: {jsonlPath}");
            Assert.Single(File.ReadAllLines(jsonlPath));
            Assert.Equal(expectedEnd, new JsonlTailReader().GetLastRecordEndTime(dir));

            // _stateStart (waktu start Service) sengaja LEBIH BARU dari akhir
            // JSONL, supaya test membedakan keduanya. Jam disuntik tetap,
            // BUKAN UtcNow: expectedEnd tanggal tetap, jadi membandingkannya
            // dengan jam runner membuat hasil bergantung tanggal mesin CI
            // (gagal di runner yang jamnya sebelum 25 Des 2026, lulus di
            // yang sesudahnya — flaky antar-run).
            var (worker, machine) = CreateWorkerWithMachine(
                new FakeSessionTracker(), new FakeLauncher(), new RecordingWatchdog(),
                new ServiceOptions { DataDirectory = dir },
                stateStart: expectedEnd.AddHours(2));

            Assert.True(machine.GetStateStartForTest() > expectedEnd);
            Assert.Equal(expectedEnd, worker.ResolveFallbackAfterTime());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>
    /// Bila belum ada file JSONL sama sekali, batas fallback adalah _stateStart.
    /// </summary>
    [Fact]
    public void ResolveFallbackAfterTime_FallsBackToStateStart_WhenNoJsonl()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wpfb-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var (worker, machine) = CreateWorkerWithMachine(
                new FakeSessionTracker(), new FakeLauncher(), new RecordingWatchdog(),
                new ServiceOptions { DataDirectory = dir });

            Assert.Equal(machine.GetStateStartForTest(), worker.ResolveFallbackAfterTime());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
