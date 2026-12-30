using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WorkPulse.Service.Agent;
using WorkPulse.Service.Configuration;
using WorkPulse.Service.Session;
using Xunit;

namespace WorkPulse.Service.Tests;

/// <summary>
/// Pengujian <see cref="AgentWatchdog"/> — khususnya fallback keras setelah cap:
/// cap percobaan/jam BUKAN kondisi berhenti; watchdog beralih ke retry cooldown
/// panjang dan mencoba lagi selamanya. Waktu dikendalikan via
/// <see cref="TimeProvider"/> palsu agar cooldown bisa diuji tanpa menunggu.
/// </summary>
public sealed class AgentWatchdogTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 24, 14, 0, 0, TimeSpan.Zero);

    // ---------- helpers ----------

    private sealed class FakeTimeProvider : TimeProvider
    {
        private DateTimeOffset _now;
        public FakeTimeProvider(DateTimeOffset start) => _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class NullScope : IDisposable
    {
        public static readonly NullScope Instance = new();
        public void Dispose()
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

    private sealed class FakeLauncher : IAgentLauncher
    {
        public int LaunchCount { get; private set; }
        public int NextPid { get; set; } = 1000;
        public bool ThrowOnLaunch { get; set; }
        public List<SessionInfo> LaunchedSessions { get; } = new();

        public Task<AgentProcessInfo> LaunchAgentAsync(SessionInfo sessionInfo, CancellationToken cancellationToken = default)
        {
            LaunchCount++;
            LaunchedSessions.Add(sessionInfo);
            if (ThrowOnLaunch)
                throw new InvalidOperationException("launch gagal (simulasi)");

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

    private static AgentWatchdog CreateWatchdog(
        FakeLauncher launcher, FakeTimeProvider time, ListLogger<AgentWatchdog> logger,
        int maxAttempts = 2, int cooldownSeconds = 900)
    {
        var restart = Options.Create(new RestartPolicyOptions
        {
            BaseDelaySeconds = 0,
            MaxDelaySeconds = 0,
            MaxAttemptsPerHour = maxAttempts,
            CooldownAfterCapSeconds = cooldownSeconds
        });
        var watchdogOpts = Options.Create(new WatchdogOptions
        {
            Enabled = true,
            LivenessCheckIntervalSeconds = 10,
            GracefulShutdownTimeoutSeconds = 10
        });
        var heartbeatOpts = Options.Create(new HeartbeatOptions
        {
            IntervalSeconds = 15,
            TimeoutSeconds = 45
        });
        return new AgentWatchdog(restart, watchdogOpts, heartbeatOpts, launcher, logger, time);
    }

    private static SessionInfo TestSession(int sessionId = 2) => SessionInfo.Create(
        sessionId, "S-1-5-21-test", "TEST\\dell", SessionState.Active,
        isConsole: true, DateTime.UtcNow);

    private static async Task RegisterAgentAsync(AgentWatchdog watchdog, FakeLauncher launcher, SessionInfo session)
    {
        var info = AgentProcessInfo.Create(
            100, session.SessionId, session.UserSid,
            new SafeProcessHandle());
        await watchdog.RegisterAsync(info, session, (s, token) => launcher.LaunchAgentAsync(s, token));
    }

    private static void KillCurrent(AgentWatchdog watchdog)
    {
        var current = watchdog.GetTrackedProcesses().Values.Single();
        current.HasExited = true;
    }

    private static int CapCriticalCount(ListLogger<AgentWatchdog> logger)
        => logger.Entries.Count(e => e.Level == LogLevel.Critical && e.Message.Contains("max restart attempts"));

    private static async Task<(FakeTimeProvider Time, FakeLauncher Launcher, ListLogger<AgentWatchdog> Logger, AgentWatchdog Watchdog)> SetupAsync(
        int maxAttempts = 2, int cooldownSeconds = 900, bool throwOnLaunch = false)
    {
        var time = new FakeTimeProvider(Start);
        var launcher = new FakeLauncher { ThrowOnLaunch = throwOnLaunch };
        var logger = new ListLogger<AgentWatchdog>();
        var watchdog = CreateWatchdog(launcher, time, logger, maxAttempts, cooldownSeconds);
        await RegisterAgentAsync(watchdog, launcher, TestSession());
        return (time, launcher, logger, watchdog);
    }

    // ---------- tests ----------

    /// <summary>
    /// Cap tercapai → tidak ada retry sebelum cooldown habis (899 detik &lt; 900).
    /// </summary>
    [Fact]
    public async Task CapReached_NoRetryBeforeCooldownExpires()
    {
        var (time, launcher, logger, watchdog) = await SetupAsync();

        for (var i = 0; i < 2; i++)
        {
            KillCurrent(watchdog);
            await watchdog.CheckAndRestartAsync();
        }

        Assert.Equal(2, launcher.LaunchCount);

        KillCurrent(watchdog);
        await watchdog.CheckAndRestartAsync();
        Assert.Equal(2, launcher.LaunchCount);
        Assert.Equal(1, CapCriticalCount(logger));

        time.Advance(TimeSpan.FromSeconds(899));
        await watchdog.CheckAndRestartAsync();
        Assert.Equal(2, launcher.LaunchCount);
        Assert.Equal(1, CapCriticalCount(logger));
    }

    /// <summary>
    /// Setelah cooldown habis (901 detik &gt; 900), retry diizinkan dan PID baru diluncurkan.
    /// </summary>
    [Fact]
    public async Task AfterCooldown_RetryAllowed()
    {
        var (time, launcher, logger, watchdog) = await SetupAsync();

        for (var i = 0; i < 2; i++)
        {
            KillCurrent(watchdog);
            await watchdog.CheckAndRestartAsync();
        }

        KillCurrent(watchdog);
        await watchdog.CheckAndRestartAsync();
        Assert.Equal(2, launcher.LaunchCount);
        Assert.Equal(1, CapCriticalCount(logger));

        time.Advance(TimeSpan.FromSeconds(901));
        await watchdog.CheckAndRestartAsync();
        Assert.Equal(3, launcher.LaunchCount);

        var current = watchdog.GetTrackedProcesses().Values.Single();
        Assert.Equal(1002, current.ProcessId);
        Assert.False(current.HasExited);
    }

    /// <summary>
    /// Retry tidak pernah berhenti total: episode cap kedua pun diikuti retry
    /// setelah cooldown. (Insiden Dell 2026-12-24: cap lama menghentikan retry
    /// selamanya karena window mengisi dirinya sendiri.)
    /// </summary>
    [Fact]
    public async Task RetryNeverStopsAfterRepeatedCaps()
    {
        var (time, launcher, logger, watchdog) = await SetupAsync();

        // Episode 1: 2 restart → cap.
        for (var i = 0; i < 2; i++)
        {
            KillCurrent(watchdog);
            await watchdog.CheckAndRestartAsync();
        }

        KillCurrent(watchdog);
        await watchdog.CheckAndRestartAsync();
        Assert.Equal(2, launcher.LaunchCount);
        Assert.Equal(1, CapCriticalCount(logger));

        // Cooldown habis → restart ke-3.
        time.Advance(TimeSpan.FromSeconds(901));
        await watchdog.CheckAndRestartAsync();
        Assert.Equal(3, launcher.LaunchCount);

        // Episode 2: restart ke-4, lalu cap lagi (Critical kedua, satu per episode).
        KillCurrent(watchdog);
        await watchdog.CheckAndRestartAsync();
        Assert.Equal(4, launcher.LaunchCount);

        KillCurrent(watchdog);
        await watchdog.CheckAndRestartAsync();
        Assert.Equal(4, launcher.LaunchCount);
        Assert.Equal(2, CapCriticalCount(logger));

        // Cooldown kedua habis → restart ke-5: retry tetap jalan.
        time.Advance(TimeSpan.FromSeconds(901));
        await watchdog.CheckAndRestartAsync();
        Assert.Equal(5, launcher.LaunchCount);
    }

    /// <summary>
    /// Cap hanya di-log Critical sekali per episode, bukan tiap cek (30 detik).
    /// </summary>
    [Fact]
    public async Task CapLoggedOnlyOncePerEpisode()
    {
        var (_, launcher, logger, watchdog) = await SetupAsync();

        for (var i = 0; i < 2; i++)
        {
            KillCurrent(watchdog);
            await watchdog.CheckAndRestartAsync();
        }

        KillCurrent(watchdog);
        await watchdog.CheckAndRestartAsync();
        Assert.Equal(1, CapCriticalCount(logger));

        for (var i = 0; i < 5; i++)
            await watchdog.CheckAndRestartAsync();

        Assert.Equal(1, CapCriticalCount(logger));
        Assert.Equal(2, launcher.LaunchCount);
    }

    /// <summary>
    /// Sliding window lama tetap berlaku: percobaan yang sudah berumur &gt; 1 jam
    /// dibuang, jadi restart diizinkan tanpa cooldown dan tanpa log Critical.
    /// </summary>
    [Fact]
    public async Task SlidingWindowOldAttemptsExpire()
    {
        var (time, launcher, logger, watchdog) = await SetupAsync();

        for (var i = 0; i < 2; i++)
        {
            KillCurrent(watchdog);
            await watchdog.CheckAndRestartAsync();
        }

        Assert.Equal(2, launcher.LaunchCount);

        time.Advance(TimeSpan.FromMinutes(61));
        KillCurrent(watchdog);
        await watchdog.CheckAndRestartAsync();

        Assert.Equal(3, launcher.LaunchCount);
        Assert.Equal(0, CapCriticalCount(logger));
    }

    /// <summary>
    /// Percobaan yang GAGAL pun dihitung ke cap — dan retry cooldown tetap
    /// terjadi meski setiap percobaan gagal (cermin insiden Dell: semua
    /// percobaan gagal DuplicateTokenEx, cap, lalu retry tidak pernah datang).
    /// </summary>
    [Fact]
    public async Task FailedAttempts_CountTowardCap_AndCooldownRetryStillHappens()
    {
        var (time, launcher, logger, watchdog) = await SetupAsync(throwOnLaunch: true);

        KillCurrent(watchdog);
        await watchdog.CheckAndRestartAsync();
        KillCurrent(watchdog);
        await watchdog.CheckAndRestartAsync();
        Assert.Equal(2, launcher.LaunchCount);

        KillCurrent(watchdog);
        await watchdog.CheckAndRestartAsync();
        Assert.Equal(2, launcher.LaunchCount);
        Assert.Equal(1, CapCriticalCount(logger));

        time.Advance(TimeSpan.FromSeconds(901));
        await watchdog.CheckAndRestartAsync();
        Assert.Equal(3, launcher.LaunchCount);
    }

    // ---------- H-C1: timeout heartbeat (45 detik) ----------

    /// <summary>
    /// H-C1: Agent hidup tapi heartbeat berhenti → setelah 45 detik tanpa
    /// heartbeat, watchdog me-restart-nya (proses hang, bukan mati).
    /// </summary>
    [Fact]
    public async Task HeartbeatTimeout_RestartsLiveButSilentAgent()
    {
        var (time, launcher, _, watchdog) = await SetupAsync();

        // Heartbeat terakhir saat registrasi + 0 detik; Agent tetap hidup.
        time.Advance(TimeSpan.FromSeconds(30));
        await watchdog.CheckAndRestartAsync();
        Assert.Equal(0, launcher.LaunchCount);

        time.Advance(TimeSpan.FromSeconds(16)); // total 46 detik tanpa heartbeat
        await watchdog.CheckAndRestartAsync();
        Assert.Equal(1, launcher.LaunchCount);
    }

    /// <summary>
    /// H-C1: heartbeat yang datang me-reset jam timeout — Agent yang
    /// heartbeat tiap 15 detik tidak pernah di-restart.
    /// </summary>
    [Fact]
    public async Task HeartbeatReceived_ResetsTimeoutClock()
    {
        var (time, launcher, _, watchdog) = await SetupAsync();

        // Heartbeat tiap 15 detik selama 90 detik: tidak ada restart.
        for (var i = 0; i < 6; i++)
        {
            time.Advance(TimeSpan.FromSeconds(15));
            await watchdog.UpdateHeartbeatAsync("2", time.GetUtcNow());
            await watchdog.CheckAndRestartAsync();
        }
        Assert.Equal(0, launcher.LaunchCount);

        // Lalu heartbeat berhenti: 46 detik kemudian restart.
        time.Advance(TimeSpan.FromSeconds(46));
        await watchdog.CheckAndRestartAsync();
        Assert.Equal(1, launcher.LaunchCount);
    }

    /// <summary>
    /// H-C1: Agent yang tidak pernah sekalipun mengirim heartbeat tetap
    /// timeout — benih heartbeat di RegisterAsync membuat jalur ini hidup
    /// (sebelumnya IsHeartbeatTimeout selalu false bila belum ada entri).
    /// </summary>
    [Fact]
    public async Task NoHeartbeatEver_TimesOutAfterRegistration()
    {
        var (time, launcher, _, watchdog) = await SetupAsync();

        time.Advance(TimeSpan.FromSeconds(44));
        await watchdog.CheckAndRestartAsync();
        Assert.Equal(0, launcher.LaunchCount);

        time.Advance(TimeSpan.FromSeconds(2)); // total 46 detik sejak registrasi
        await watchdog.CheckAndRestartAsync();
        Assert.Equal(1, launcher.LaunchCount);
    }

    /// <summary>
    /// H-C1: heartbeat untuk sesi yang tidak dikenal diabaikan (tidak melempar,
    /// tidak me-restart apa pun).
    /// </summary>
    [Fact]
    public async Task HeartbeatForUnknownSession_IsIgnored()
    {
        var (time, launcher, _, watchdog) = await SetupAsync();

        await watchdog.UpdateHeartbeatAsync("999", time.GetUtcNow());
        time.Advance(TimeSpan.FromSeconds(60));
        await watchdog.CheckAndRestartAsync();
        // Restart yang terjadi di sini HANYA karena benih registrasi (46 detik
        // tanpa heartbeat untuk sesi 2), bukan karena heartbeat sesi 999.
        Assert.Equal(1, launcher.LaunchCount);
    }
}
