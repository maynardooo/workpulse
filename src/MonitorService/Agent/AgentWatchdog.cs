using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MonitoringKantor.Service.Configuration;
using MonitoringKantor.Service.Session;

namespace MonitoringKantor.Service.Agent;

/// <summary>
/// Implementasi <see cref="IAgentWatchdog"/>: memantau liveness proses Agent per PID
/// dan me-restart yang sudah exit dengan exponential backoff serta batas percobaan
/// per jam (sliding window). Liveness dicek via <see cref="IAgentLauncher.IsProcessAlive"/>.
/// </summary>
public sealed class AgentWatchdog : IAgentWatchdog
{
    private readonly RestartPolicyOptions _restartPolicy;
    private readonly WatchdogOptions _watchdogOptions;
    private readonly HeartbeatOptions _heartbeatOptions;
    private readonly IAgentLauncher _launcher;
    private readonly ILogger<AgentWatchdog> _logger;
    private readonly ConcurrentDictionary<int, TrackedAgent> _tracked = new();
    private readonly ConcurrentDictionary<int, DateTimeOffset> _lastHeartbeatByPid = new();

    /// <inheritdoc />
    public bool IsRunning => !_tracked.IsEmpty;

    public AgentWatchdog(
        IOptions<RestartPolicyOptions> restartPolicy,
        IOptions<WatchdogOptions> watchdogOptions,
        IOptions<HeartbeatOptions> heartbeatOptions,
        IAgentLauncher launcher,
        ILogger<AgentWatchdog> logger)
    {
        _restartPolicy = restartPolicy?.Value ?? throw new ArgumentNullException(nameof(restartPolicy));
        _watchdogOptions = watchdogOptions?.Value ?? throw new ArgumentNullException(nameof(watchdogOptions));
        _heartbeatOptions = heartbeatOptions?.Value ?? throw new ArgumentNullException(nameof(heartbeatOptions));
        _launcher = launcher ?? throw new ArgumentNullException(nameof(launcher));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public Task RegisterAsync(
        AgentProcessInfo processInfo,
        SessionInfo sessionInfo,
        Func<SessionInfo, CancellationToken, Task<AgentProcessInfo>> launchFunc,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(processInfo);
        ArgumentNullException.ThrowIfNull(sessionInfo);
        ArgumentNullException.ThrowIfNull(launchFunc);
        cancellationToken.ThrowIfCancellationRequested();

        _tracked[processInfo.ProcessId] = new TrackedAgent
        {
            ProcessInfo = processInfo,
            SessionInfo = sessionInfo,
            LaunchFunc = launchFunc,
            RestartCount = 0,
            LastRestartTime = DateTime.UtcNow,
            RestartTimes = new List<DateTime>()
        };

        _logger.LogInformation(
            "Watchdog: registered Agent PID={ProcessId} SessionId={SessionId} UserSid={UserSid}",
            processInfo.ProcessId, processInfo.SessionId, processInfo.UserSid);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task UnregisterAsync(int processId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_tracked.TryRemove(processId, out var removed))
        {
            _logger.LogInformation(
                "Watchdog: unregistered Agent PID={ProcessId} SessionId={SessionId}",
                processId, removed.ProcessInfo.SessionId);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task CheckAndRestartAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!_watchdogOptions.Enabled)
        {
            _logger.LogDebug("Watchdog disabled; skipping liveness check");
            return;
        }

        // Snapshot agar iterasi aman walau dictionary berubah saat restart.
        var snapshot = _tracked.Values.ToList();
        foreach (var tracked in snapshot)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!IsAlive(tracked.ProcessInfo) || IsHeartbeatTimeout(tracked))
            {
                await TryRestartAsync(tracked, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc />
    public IReadOnlyDictionary<int, AgentProcessInfo> GetTrackedProcesses()
    {
        return _tracked.ToDictionary(kvp => kvp.Key, kvp => kvp.Value.ProcessInfo);
    }

    /// <inheritdoc />
    public Task UpdateHeartbeatAsync(string sessionId, DateTimeOffset receivedAt, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        foreach (var tracked in _tracked.Values)
        {
            if (tracked.ProcessInfo.SessionId.ToString() == sessionId)
            {
                _lastHeartbeatByPid[tracked.ProcessInfo.ProcessId] = receivedAt;
                _logger.LogDebug(
                    "Watchdog: updated heartbeat for PID={ProcessId} SessionId={SessionId} at {ReceivedAt}",
                    tracked.ProcessInfo.ProcessId, sessionId, receivedAt);
                break;
            }
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Mengecek apakah proses Agent masih hidup. Mengembalikan false jika
    /// <see cref="AgentProcessInfo.HasExited"/> sudah true, handle tidak valid,
    /// atau <see cref="IAgentLauncher.IsProcessAlive"/> mengembalikan false.
    /// Kegagalan saat pengecekan dianggap sebagai proses mati (fail-closed).
    /// </summary>
    private bool IsAlive(AgentProcessInfo processInfo)
    {
        if (processInfo.HasExited)
        {
            return false;
        }

        try
        {
            return _launcher.IsProcessAlive(processInfo);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Watchdog: liveness check failed for PID={ProcessId}; treating as exited",
                processInfo.ProcessId);
            return false;
        }
    }

    private bool IsHeartbeatTimeout(TrackedAgent tracked)
    {
        if (!_lastHeartbeatByPid.TryGetValue(tracked.ProcessInfo.ProcessId, out var last))
        {
            return false;
        }

        var elapsed = DateTimeOffset.UtcNow - last;
        if (elapsed <= TimeSpan.FromSeconds(_heartbeatOptions.TimeoutSeconds))
        {
            return false;
        }

        _logger.LogWarning(
            "Watchdog: heartbeat timeout for PID={ProcessId} SessionId={SessionId} after {Elapsed}",
            tracked.ProcessInfo.ProcessId,
            tracked.ProcessInfo.SessionId,
            elapsed);
        return true;
    }

    /// <summary>
    /// Mencoba me-restart satu Agent yang sudah exit. Menghormati batas percobaan
    /// per jam (sliding window) dan menunggu backoff eksponensial sebelum relaunch.
    /// Jika launch gagal, failure dicatat tanpa menaikkan RestartCount agar
    /// percobaan berikutnya tetap bisa dilakukan.
    /// </summary>
    private async Task TryRestartAsync(TrackedAgent tracked, CancellationToken cancellationToken)
    {
        // Cegah dua restart bersamaan untuk Agent yang sama.
        lock (tracked.SyncRoot)
        {
            if (tracked.RestartInProgress)
            {
                return;
            }

            tracked.RestartInProgress = true;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            var now = DateTime.UtcNow;

            // Sliding window 1 jam: buang waktu restart yang sudah lewat 1 jam.
            var oneHourAgo = now.AddHours(-1);
            lock (tracked.SyncRoot)
            {
                tracked.RestartTimes.RemoveAll(t => t < oneHourAgo);
                tracked.MaxAttemptsReached = tracked.RestartTimes.Count >= _restartPolicy.MaxAttemptsPerHour;
            }

            if (tracked.MaxAttemptsReached)
            {
                _logger.LogCritical(
                    "Watchdog: max restart attempts reached for PID={ProcessId} SessionId={SessionId} " +
                    "({MaxAttempts} attempts/hour). Restart dihentikan; butuh intervensi manual.",
                    tracked.ProcessInfo.ProcessId, tracked.ProcessInfo.SessionId,
                    _restartPolicy.MaxAttemptsPerHour);
                return;
            }

            var delay = CalculateBackoffDelay(tracked.RestartCount);
            _logger.LogInformation(
                "Watchdog: Agent PID={ProcessId} SessionId={SessionId} exited (exit code {ExitCode}); " +
                "restarting in {DelayMs} ms (attempt {Attempt})",
                tracked.ProcessInfo.ProcessId, tracked.ProcessInfo.SessionId,
                tracked.ProcessInfo.ExitCode, (int)delay.TotalMilliseconds, tracked.RestartCount + 1);

            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);

            AgentProcessInfo newProcessInfo;
            try
            {
                newProcessInfo = await tracked.LaunchFunc(tracked.SessionInfo, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Launch gagal: catat failure, jangan naikkan RestartCount.
                // Entry tetap terdaftar agar percobaan berikutnya bisa dilakukan.
                lock (tracked.SyncRoot)
                {
                    tracked.LastRestartTime = DateTime.UtcNow;
                    tracked.RestartTimes.Add(DateTime.UtcNow);
                }

                _logger.LogError(
                    ex,
                    "Watchdog: failed to restart Agent for SessionId={SessionId} (old PID={ProcessId}); " +
                    "will retry on next check",
                    tracked.SessionInfo.SessionId, tracked.ProcessInfo.ProcessId);
                return;
            }

            var oldPid = tracked.ProcessInfo.ProcessId;
            var restarted = tracked.ProcessInfo.WithRestart(
                newProcessInfo.ProcessId, newProcessInfo.ProcessHandle);

            lock (tracked.SyncRoot)
            {
                tracked.ProcessInfo = restarted;
                tracked.RestartCount++;
                tracked.LastRestartTime = DateTime.UtcNow;
                tracked.RestartTimes.Add(DateTime.UtcNow);
                tracked.MaxAttemptsReached = false;
            }

            // Pindahkan entry dictionary dari PID lama ke PID baru.
            _tracked.TryRemove(oldPid, out _);
            _tracked[restarted.ProcessId] = tracked;

            _logger.LogInformation(
                "Watchdog: restarted Agent for SessionId={SessionId}: PID {OldPid} -> {NewPid} " +
                "(restart count {RestartCount})",
                restarted.SessionId, oldPid, restarted.ProcessId, restarted.RestartCount);
        }
        finally
        {
            lock (tracked.SyncRoot)
            {
                tracked.RestartInProgress = false;
            }
        }
    }

    /// <summary>
    /// Menghitung delay backoff eksponensial: BaseDelayMs * BackoffMultiplier^attempt,
    /// dibatasi MaxDelayMs, ditambah jitter acak ±JitterFactor.
    /// </summary>
    private TimeSpan CalculateBackoffDelay(int attempt)
    {
        var delayMs = _restartPolicy.BaseDelayMs * Math.Pow(_restartPolicy.BackoffMultiplier, attempt);
        var maxDelayMs = _restartPolicy.MaxDelayMs;

        if (delayMs > maxDelayMs)
        {
            delayMs = maxDelayMs;
        }

        var jitterRange = delayMs * _restartPolicy.JitterFactor;
        var jitter = (Random.Shared.NextDouble() * 2 - 1) * jitterRange;
        delayMs += jitter;

        if (delayMs < 0)
        {
            delayMs = 0;
        }

        return TimeSpan.FromMilliseconds(delayMs);
    }

    /// <summary>
    /// State internal satu Agent yang diawasi. Diakses dari satu thread
    /// (loop MonitorWorker) namun dilindungi SyncRoot untuk keamanan.
    /// </summary>
    private sealed class TrackedAgent
    {
        public required AgentProcessInfo ProcessInfo { get; set; }
        public required SessionInfo SessionInfo { get; init; }
        public required Func<SessionInfo, CancellationToken, Task<AgentProcessInfo>> LaunchFunc { get; init; }
        public int RestartCount { get; set; }
        public DateTime LastRestartTime { get; set; }
        public List<DateTime> RestartTimes { get; init; } = new();
        public bool MaxAttemptsReached { get; set; }
        public bool RestartInProgress { get; set; }
        public object SyncRoot { get; } = new();
    }
}
