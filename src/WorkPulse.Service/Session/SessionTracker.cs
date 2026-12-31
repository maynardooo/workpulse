using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Runtime.Versioning;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using Microsoft.Extensions.Logging;
using WorkPulse.Service.Configuration;
using WorkPulse.Service.Session;

namespace WorkPulse.Service.Session;

[SupportedOSPlatform("windows")]
public sealed class SessionTracker : ISessionTracker
{
    private readonly ILogger<SessionTracker> _logger;
    private readonly SessionWindow? _window;
    private readonly bool _enumerateSessions;
    private readonly ConcurrentDictionary<int, SessionInfo> _sessions = new();
    private readonly object _lock = new();
    private bool _isRunning;
    private bool _disposed;

    public event EventHandler<SessionChangeEventArgs>? SessionChanged;
    public bool IsRunning => _isRunning;

    public SessionTracker(ILogger<SessionTracker> logger)
        : this(logger, createWindow: true)
    {
    }

    /// <summary>
    /// Konstruktor khusus tes (H-T1): <paramref name="createWindow"/> false
    /// melewati pembuatan SessionWindow (user32.dll + WTSRegisterSessionNotification)
    /// yang tidak ada di Linux, agar lifecycle dan logika cache sesi kelas
    /// ASLI ini bisa diuji di viculus. Perilaku produksi (ctor publik) tidak
    /// berubah: jendela selalu dibuat.
    /// </summary>
    internal SessionTracker(ILogger<SessionTracker> logger, bool createWindow,
        bool enumerateSessions = true)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _window = createWindow ? new SessionWindow(OnSessionChangeCallback) : null;
        // Seam tes: enumerasi WTS asli membuat isi cache bergantung sesi/
        // privilege mesin runner; tes cache menyuntik sesi sendiri.
        _enumerateSessions = enumerateSessions;
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(SessionTracker));
        if (_isRunning) return;
        _logger.LogInformation("Starting session tracker");
        if (_enumerateSessions)
            await EnumerateAndCacheSessionsAsync(cancellationToken);
        _isRunning = true;
        _logger.LogInformation("Session tracker started");
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (!_isRunning) return;
        _logger.LogInformation("Stopping session tracker");
        _isRunning = false;
        _window?.Dispose();
        // Close all token handles on stop
        foreach (var s in _sessions.Values)
        {
            if (s.UserToken != nint.Zero)
            {
                try { WtsApi.CloseHandle(s.UserToken); } catch { }
            }
        }
        _sessions.Clear();
        _logger.LogInformation("Session tracker stopped");
        await Task.CompletedTask;
    }

    /// <summary>
    /// Mendapatkan waktu logon sesi (DEPRECATED untuk timestamp lock/unlock).
    /// Catatan: WTSLogonTime sering gagal (ERROR_NOT_SUPPORTED) dan fallback ke DateTime.UtcNow
    /// yang hanya di-refresh tiap ~30 detik oleh WTS. Untuk timestamp lock/unlock/sleep/wake,
    /// gunakan waktu event diterima (DateTimeOffset.Now) di WorkPulseWorker, BUKAN method ini.
    /// Method ini disimpan untuk kompatibilitas interface tapi tidak dipakai untuk state transition.
    /// </summary>
    public DateTime GetSessionTime(int sessionId)
    {
        if (_sessions.TryGetValue(sessionId, out var s)) return s.LogonTime;
        return DateTime.UtcNow;
    }

    public async Task<IReadOnlyList<SessionInfo>> GetActiveConsoleSessionsAsync(CancellationToken cancellationToken = default)
    {
        if (_enumerateSessions)
            await EnumerateAndCacheSessionsAsync(cancellationToken).ConfigureAwait(false);
        var result = new List<SessionInfo>();
        lock (_lock)
        {
            foreach (var s in _sessions.Values)
                if (s.IsConsole && (s.State == SessionState.Active || s.State == SessionState.Connected)) result.Add(s);
        }
        return await Task.FromResult(result.AsReadOnly());
    }

    public async Task<SessionInfo?> GetSessionAsync(int sessionId, CancellationToken cancellationToken = default)
    {
        _sessions.TryGetValue(sessionId, out var s);
        return await Task.FromResult(s);
    }

    public int GetActiveConsoleSessionId() => WtsApi.WTSGetActiveConsoleSessionId();

    public nint GetUserToken(int sessionId)
    {
        return WtsApi.WTSQueryUserToken(sessionId, out var token) ? token : nint.Zero;
    }

    private void OnSessionChangeCallback(int sessionId, SessionChangeReason reason)
    {
        if (!_isRunning) return;
        _logger.LogDebug("Session change: SessionId={SessionId}, Reason={Reason}", sessionId, reason);
        var args = SessionChangeEventArgs.Create(sessionId, reason);
        UpdateSessionCache(sessionId, reason);
        SessionChanged?.Invoke(this, args);
    }

    private void UpdateSessionCache(int sessionId, SessionChangeReason reason)
    {
        lock (_lock)
        {
            switch (reason)
            {
                case SessionChangeReason.Logon:
                case SessionChangeReason.ConsoleConnect:
                case SessionChangeReason.RemoteConnect:
                    RefreshSessionInfo(sessionId); break;
                case SessionChangeReason.Logoff:
                case SessionChangeReason.ConsoleDisconnect:
                case SessionChangeReason.RemoteDisconnect:
                    _sessions.TryRemove(sessionId, out _); break;
                case SessionChangeReason.Lock:
                case SessionChangeReason.Unlock:
                    if (_sessions.TryGetValue(sessionId, out var e))
                        _sessions[sessionId] = e with { State = reason == SessionChangeReason.Lock ? SessionState.Idle : SessionState.Active };
                    break;
            }
        }
    }

    private void RefreshSessionInfo(int sessionId)
    {
        try
        {
            var info = WtsApi.GetSessionInfo(sessionId);
            if (!info.HasValue)
            {
                _logger.LogWarning("GetSessionInfo tidak dapat membaca informasi untuk SessionId={SessionId}; sesi diabaikan.", sessionId);
                return;
            }
            var (userName, domainName, connectState, logonTime) = info.Value;

            // Skip sessions with empty username or non-active console state
            if (string.IsNullOrWhiteSpace(userName) || connectState != WtsApi.WtsConnectState.WTSActive)
            {
                _logger.LogDebug("Skipping SessionId={SessionId}: userName='{UserName}', connectState={ConnectState}", sessionId, userName, connectState);
                return;
            }

            var fullUserName = string.IsNullOrEmpty(domainName) ? userName : $"{domainName}\\{userName}";
            var isConsole = connectState == WtsApi.WtsConnectState.WTSActive || connectState == WtsApi.WtsConnectState.WTSConnected;

            // Query user token
            var hasToken = WtsApi.WTSQueryUserToken(sessionId, out var token);
            if (!hasToken || token == nint.Zero)
            {
                _logger.LogWarning("WTSQueryUserToken gagal untuk SessionId={SessionId}; sesi diabaikan.", sessionId);
                return;
            }

            // Read SID from token instead of NTAccount.Translate (deterministic, works for MSA/Entra ID)
            // Retry with backoff: 500ms → 1s → 2s → 4s → 4s (max 5 attempts)
            string userSid = ReadSidWithRetry(token, sessionId, fullUserName);

            var session = SessionInfo.Create(sessionId, userSid, fullUserName, WtsApi.ToSessionState(connectState), isConsole, logonTime, token);

            // Close old token if exists
            if (_sessions.TryGetValue(sessionId, out var oldSession) && oldSession.UserToken != nint.Zero)
            {
                try { WtsApi.CloseHandle(oldSession.UserToken); } catch { }
            }

            _sessions[sessionId] = session;
        }
        catch (Exception ex) { _logger.LogError(ex, "Failed to refresh session info for SessionId={SessionId}", sessionId); }
    }

    /// <summary>
    /// Baca SID dari token Windows dengan retry + backoff eksponensial.
    /// Interval: 500ms, 1s, 2s, 4s, 4s (maks 5 percobaan).
    /// </summary>
    private string ReadSidWithRetry(nint token, int sessionId, string fullUserName)
    {
        var delays = new[] { 500, 1000, 2000, 4000, 4000 };

        for (int attempt = 0; attempt < delays.Length; attempt++)
        {
            try
            {
                using var identity = new WindowsIdentity(token);
                var sid = identity.User?.Value;
                if (!string.IsNullOrEmpty(sid))
                {
                    if (attempt > 0)
                        _logger.LogInformation("Berhasil membaca SID untuk SessionId={SessionId} pada percobaan ke-{Attempt}", sessionId, attempt + 1);
                    return sid!;
                }
                throw new InvalidOperationException("WindowsIdentity.User is null or empty");
            }
            catch (Exception ex)
            {
                if (attempt == delays.Length - 1)
                {
                    // Last attempt failed, log error and fallback
                    _logger.LogError(ex, "Gagal membaca SID dari token untuk SessionId={SessionId} setelah {Attempts} percobaan; fallback ke NTAccount.Translate", sessionId, delays.Length);
                    try { return new NTAccount(fullUserName).Translate(typeof(SecurityIdentifier)).Value; }
                    catch { return $"UNKNOWN-{fullUserName.GetHashCode()}"; }
                }

                _logger.LogDebug("Percobaan ke-{Attempt} gagal baca SID untuk SessionId={SessionId}: {Error}. Retry dalam {Delay}ms...",
                    attempt + 1, sessionId, ex.Message, delays[attempt]);
                Thread.Sleep(delays[attempt]);
            }
        }

        // Should never reach here, but compiler needs it
        return $"UNKNOWN-{fullUserName.GetHashCode()}";
    }

    private Task EnumerateAndCacheSessionsAsync(CancellationToken cancellationToken)
    {
        try { foreach (var s in WtsApi.EnumerateSessions()) { cancellationToken.ThrowIfCancellationRequested(); RefreshSessionInfo(s.SessionId); } }
        catch (Exception ex) { _logger.LogError(ex, "Failed to enumerate sessions on startup"); }
        return Task.CompletedTask;
    }

    private static string GetUserSid(string userName)
    {
        try { return new NTAccount(userName).Translate(typeof(SecurityIdentifier)).Value; }
        catch { return $"UNKNOWN-{userName.GetHashCode()}"; }
    }

    // ---------- seam tes (H-T1) ----------

    /// <summary>
    /// Menyuntikkan satu sesi ke cache (tanpa WTS) agar transisi cache
    /// (Lock/Unlock/Logoff) bisa diuji di Linux. Di produksi cache hanya
    /// diisi lewat <see cref="RefreshSessionInfo"/> (WTS, Windows-only).
    /// </summary>
    internal void InjectSessionForTest(SessionInfo session)
    {
        ArgumentNullException.ThrowIfNull(session);
        _sessions[session.SessionId] = session;
    }

    /// <summary>
    /// Memicu jalur callback perubahan sesi yang sama seperti yang dipanggil
    /// SessionWindow saat WTS mengirim WM_WTSSESSION_CHANGE — agar logika
    /// <c>UpdateSessionCache</c> + event <see cref="SessionChanged"/> bisa
    /// diuji di Linux tanpa jendela Windows.
    /// </summary>
    internal void SimulateSessionChangeForTest(int sessionId, SessionChangeReason reason)
        => OnSessionChangeCallback(sessionId, reason);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { StopAsync(CancellationToken.None).Wait(TimeSpan.FromSeconds(5)); } catch { }
        _window?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        try { await StopAsync(CancellationToken.None); } catch { }
        _window?.Dispose();
    }
}