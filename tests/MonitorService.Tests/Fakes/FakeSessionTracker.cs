using System.Collections.Concurrent;
using MonitoringKantor.Service.Session;

namespace MonitoringKantor.Service.Tests.Fakes;

/// <summary>
/// Fake implementation of ISessionTracker for unit testing.
/// Simulates session changes without requiring Windows APIs.
/// </summary>
public sealed class FakeSessionTracker : ISessionTracker
{
    private readonly ConcurrentDictionary<int, SessionInfo> _sessions = new();
    private readonly ConcurrentQueue<SessionChangeEventArgs> _eventQueue = new();
    private bool _isRunning;
    private bool _disposed;

    public event EventHandler<SessionChangeEventArgs>? SessionChanged;

    public bool IsRunning => _isRunning;

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(FakeSessionTracker));
        _isRunning = true;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        _isRunning = false;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<SessionInfo>> GetActiveConsoleSessionsAsync(CancellationToken cancellationToken = default)
    {
        var sessions = _sessions.Values
            .Where(s => s.IsConsole && (s.State == SessionState.Active || s.State == SessionState.Connected))
            .ToList()
            .AsReadOnly();
        return Task.FromResult<IReadOnlyList<SessionInfo>>(sessions);
    }

    public Task<SessionInfo?> GetSessionAsync(int sessionId, CancellationToken cancellationToken = default)
    {
        _sessions.TryGetValue(sessionId, out var session);
        return Task.FromResult(session);
    }

    public int GetActiveConsoleSessionId()
    {
        var session = _sessions.Values
            .FirstOrDefault(s => s.IsConsole && (s.State == SessionState.Active || s.State == SessionState.Connected));
        return session?.SessionId ?? 0;
    }

    public nint GetUserToken(int sessionId)
    {
        _sessions.TryGetValue(sessionId, out var session);
        return session?.UserToken ?? nint.Zero;
    }

    public void Dispose()
    {
        _disposed = true;
        _isRunning = false;
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Menambahkan atau memperbarui sesi untuk testing.
    /// </summary>
    public void AddOrUpdateSession(SessionInfo session)
    {
        var oldSession = _sessions.GetValueOrDefault(session.SessionId);
        _sessions[session.SessionId] = session;

        // Fire event jika sesi baru (logon) atau state berubah
        if (oldSession == null || oldSession.State != session.State)
        {
            var reason = MapStateToReason(session.State);
            var args = SessionChangeEventArgs.Create(session.SessionId, reason);
            _eventQueue.Enqueue(args);
            SessionChanged?.Invoke(this, args);
        }
    }

    /// <summary>
    /// Menghapus sesi untuk testing (simulasi logoff).
    /// </summary>
    public void RemoveSession(int sessionId)
    {
        if (_sessions.TryRemove(sessionId, out var session))
        {
            var args = SessionChangeEventArgs.Create(sessionId, SessionChangeReason.Logoff);
            _eventQueue.Enqueue(args);
            SessionChanged?.Invoke(this, args);
        }
    }

    /// <summary>
    /// Mensimulasikan event perubahan sesi (logon, logoff, lock, unlock).
    /// </summary>
    public void SimulateSessionChange(int sessionId, SessionChangeReason reason)
    {
        if (_sessions.TryGetValue(sessionId, out var session))
        {
            var newState = MapReasonToState(reason);
            var updatedSession = session with { State = newState };
            // ConsoleConnect/Disconnect mengubah apakah sesi ini console session.
            if (reason == SessionChangeReason.ConsoleConnect)
            {
                updatedSession = updatedSession with { IsConsole = true };
            }
            else if (reason == SessionChangeReason.ConsoleDisconnect)
            {
                updatedSession = updatedSession with { IsConsole = false };
            }
            _sessions[sessionId] = updatedSession;

            var args = SessionChangeEventArgs.Create(sessionId, reason);
            _eventQueue.Enqueue(args);
            SessionChanged?.Invoke(this, args);
        }
    }

    /// <summary>
    /// Mengambil event yang sudah di-fire (untuk verifikasi test).
    /// </summary>
    public bool TryDequeueEvent(out SessionChangeEventArgs? args)
    {
        return _eventQueue.TryDequeue(out args!);
    }

    /// <summary>
    /// Membersihkan semua sesi dan event.
    /// </summary>
    public void Clear()
    {
        _sessions.Clear();
        while (_eventQueue.TryDequeue(out _)) { }
    }

    private static SessionState MapReasonToState(SessionChangeReason reason) => reason switch
    {
        SessionChangeReason.Logon => SessionState.Active,
        SessionChangeReason.Logoff => SessionState.Disconnected,
        SessionChangeReason.Lock => SessionState.Idle,
        SessionChangeReason.Unlock => SessionState.Active,
        SessionChangeReason.ConsoleConnect => SessionState.Connected,
        SessionChangeReason.ConsoleDisconnect => SessionState.Disconnected,
        SessionChangeReason.RemoteConnect => SessionState.Connected,
        SessionChangeReason.RemoteDisconnect => SessionState.Disconnected,
        _ => SessionState.Unknown
    };

    private static SessionChangeReason MapStateToReason(SessionState state) => state switch
    {
        SessionState.Active => SessionChangeReason.Logon,
        SessionState.Disconnected => SessionChangeReason.Logoff,
        SessionState.Idle => SessionChangeReason.Lock,
        SessionState.Connected => SessionChangeReason.ConsoleConnect,
        _ => SessionChangeReason.Unknown
    };
}