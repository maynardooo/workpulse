using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Runtime.Versioning;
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
    private readonly SessionWindow _window;
    private readonly ConcurrentDictionary<int, SessionInfo> _sessions = new();
    private readonly object _lock = new();
    private bool _isRunning;
    private bool _disposed;

    public event EventHandler<SessionChangeEventArgs>? SessionChanged;
    public bool IsRunning => _isRunning;

    public SessionTracker(ILogger<SessionTracker> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _window = new SessionWindow(OnSessionChangeCallback);
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(SessionTracker));
        if (_isRunning) return;
        _logger.LogInformation("Starting session tracker");
        await EnumerateAndCacheSessionsAsync(cancellationToken);
        _isRunning = true;
        _logger.LogInformation("Session tracker started");
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (!_isRunning) return;
        _logger.LogInformation("Stopping session tracker");
        _isRunning = false;
        _window.Dispose();
        _sessions.Clear();
        _logger.LogInformation("Session tracker stopped");
        await Task.CompletedTask;
    }

    /// <summary>
    /// Mendapatkan waktu logon sesi (DEPRECATED untuk timestamp lock/unlock).
    /// Catatan: WTSLogonTime sering gagal (ERROR_NOT_SUPPORTED) dan fallback ke DateTime.UtcNow
    /// yang hanya di-refresh tiap ~30 detik oleh WTS. Untuk timestamp lock/unlock/sleep/wake,
    /// gunakan waktu event diterima (DateTimeOffset.Now) di MonitorWorker, BUKAN method ini.
    /// Method ini disimpan untuk kompatibilitas interface tapi tidak dipakai untuk state transition.
    /// </summary>
    public DateTime GetSessionTime(int sessionId)
    {
        if (_sessions.TryGetValue(sessionId, out var s)) return s.LogonTime;
        return DateTime.UtcNow;
    }

    public async Task<IReadOnlyList<SessionInfo>> GetActiveConsoleSessionsAsync(CancellationToken cancellationToken = default)
    {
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
            var fullUserName = string.IsNullOrEmpty(domainName) ? userName : $"{domainName}\\{userName}";
            var isConsole = connectState == WtsApi.WtsConnectState.WTSActive || connectState == WtsApi.WtsConnectState.WTSConnected;
            WtsApi.WTSQueryUserToken(sessionId, out var token);
            var session = SessionInfo.Create(sessionId, GetUserSid(fullUserName), fullUserName, WtsApi.ToSessionState(connectState), isConsole, logonTime, token);
            _sessions[sessionId] = session;
        }
        catch (Exception ex) { _logger.LogError(ex, "Failed to refresh session info for SessionId={SessionId}", sessionId); }
    }

    private async Task EnumerateAndCacheSessionsAsync(CancellationToken cancellationToken)
    {
        try { foreach (var s in WtsApi.EnumerateSessions()) { cancellationToken.ThrowIfCancellationRequested(); RefreshSessionInfo(s.SessionId); } }
        catch (Exception ex) { _logger.LogError(ex, "Failed to enumerate sessions on startup"); }
    }

    private static string GetUserSid(string userName)
    {
        try { return new NTAccount(userName).Translate(typeof(SecurityIdentifier)).Value; }
        catch { return $"UNKNOWN-{userName.GetHashCode()}"; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { StopAsync(CancellationToken.None).Wait(TimeSpan.FromSeconds(5)); } catch { }
        _window.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        try { await StopAsync(CancellationToken.None); } catch { }
        _window.Dispose();
    }
}