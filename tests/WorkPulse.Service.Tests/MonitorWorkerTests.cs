using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Runtime.Versioning;
using WorkPulse.Core.Collection;
using WorkPulse.Service;
using WorkPulse.Service.Agent;
using WorkPulse.Service.Configuration;
using WorkPulse.Service.IPC;
using WorkPulse.Service.Session;
using Xunit;

namespace WorkPulse.Service.Tests;

/// <summary>
/// Pengujian <see cref="MonitorWorker"/>: retry watchdog saat Unlock, dan
/// refresh token saat watchdog me-restart Agent. Dijalankan di Linux juga
/// (semua dependensi di-fake; StateMachine + ShutdownEventLogFallback asli).
/// </summary>
public sealed class MonitorWorkerTests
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

        public IReadOnlyDictionary<int, AgentProcessInfo> GetTrackedProcesses()
            => new Dictionary<int, AgentProcessInfo>();
    }

    // ---------- helpers ----------

    private static SessionInfo TestSession(int sessionId, nint userToken) => SessionInfo.Create(
        sessionId, "S-1-5-21-1000-1000-1000-1000", "TEST\\dell", SessionState.Active,
        isConsole: true, DateTime.UtcNow, userToken);

    private static (StateMachine Machine, ShutdownEventLogFallback Fallback) CreateStateDeps()
    {
        var writer = new MockJsonLStateWriter();
        var clock = new FakeClock(DateTimeOffset.UtcNow);
        var machine = new StateMachine(writer, clock, NullLogger<StateMachine>.Instance);
#pragma warning disable CA1416 // ShutdownEventLogFallback is Windows-only; test ini hanya memakai jalur yang platform-agnostic.
        var fallback = new ShutdownEventLogFallback(writer, NullLogger<ShutdownEventLogFallback>.Instance);
#pragma warning restore CA1416
        return (machine, fallback);
    }

    private static MonitorWorker CreateWorker(
        FakeSessionTracker tracker, IAgentLauncher launcher, IAgentWatchdog watchdog,
        ILogger<MonitorWorker>? logger = null)
    {
        var (machine, fallback) = CreateStateDeps();
        return new MonitorWorker(
            tracker, launcher, watchdog, new FakePipeServer(), machine, fallback,
            Options.Create(new ServiceOptions()), logger ?? NullLogger<MonitorWorker>.Instance);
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
        Assert.True(await Task.WhenAny(tracker.Started.Task, Task.Delay(5000)) == tracker.Started.Task);

        // Beri waktu reconcile awal selesai (ia memanggil CheckAndRestartAsync
        // sekali); catat hitungannya agar test membuktikan Unlock menambahkannya.
        await Task.Delay(500);
        var before = watchdog.CheckCount;

        tracker.Raise(SessionChangeReason.Unlock, 2);

        Assert.True(await WaitUntilAsync(() => watchdog.CheckCount > before, TimeSpan.FromSeconds(5)));
        var stopTask = worker.StopAsync(CancellationToken.None);
        Assert.True(await Task.WhenAny(stopTask, Task.Delay(5000)) == stopTask);
    }

    /// <summary>
    /// Watchdog me-restart Agent dengan token user SEGAR (di-query ulang dari
    /// tracker), bukan token dari SessionInfo yang ditangkap saat registrasi.
    /// Token tangkapan sudah mati karena SessionTracker menutup handle token
    /// lama tiap enumerasi 30 detik — retry dengan token itu selalu gagal
    /// DuplicateTokenEx Win32 Error 6 (insiden Dell 2026-12-24).
    /// </summary>
    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task WatchdogRestart_UsesFreshSessionToken()
    {
        if (!OperatingSystem.IsWindows())
            return; // IsValidUserSid (SecurityIdentifier) hanya jalan di Windows;
                    // jalur launch MonitorWorker tidak bisa diuji di Linux.
                    // Logika refresh-nya diuji oleh LaunchAgentWithFreshSession_UsesFreshToken.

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
        var workerLogger = new ListLogger<MonitorWorker>();
        var worker = CreateWorker(tracker, launcher, watchdog, workerLogger);

        // Sesi awal dengan token 111; Logon → launch + registrasi watchdog.
        var stale = TestSession(2, (nint)111);
        tracker.SessionToReturn = stale;
        using var cts = new CancellationTokenSource();
        await worker.StartAsync(cts.Token);
        Assert.True(await Task.WhenAny(tracker.Started.Task, Task.Delay(5000)) == tracker.Started.Task);

        tracker.Raise(SessionChangeReason.Logon, 2);
        if (!await WaitUntilAsync(() => launcher.LaunchedSessions.Count >= 1, TimeSpan.FromSeconds(5)))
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
        Assert.True(await WaitUntilAsync(() => launcher.LaunchedSessions.Count >= 2, TimeSpan.FromSeconds(5)));
        Assert.Equal((nint)222, launcher.LaunchedSessions[1].UserToken);

        var stopTask = worker.StopAsync(CancellationToken.None);
        Assert.True(await Task.WhenAny(stopTask, Task.Delay(5000)) == stopTask);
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
}
