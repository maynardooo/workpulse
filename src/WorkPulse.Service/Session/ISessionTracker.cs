using System;
using System.Security.Principal;

namespace WorkPulse.Service.Session;

/// <summary>
/// Interface untuk melacak sesi Windows pengguna (logon, logoff, lock, unlock, dll).
/// Implementasi nyata menggunakan P/Invoke WTSAPI32.dll.
/// </summary>
public interface ISessionTracker : IDisposable, IAsyncDisposable
{
    event EventHandler<SessionChangeEventArgs>? SessionChanged;

    Task StartAsync(CancellationToken cancellationToken = default);
    Task StopAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SessionInfo>> GetActiveConsoleSessionsAsync(CancellationToken cancellationToken = default);
    Task<SessionInfo?> GetSessionAsync(int sessionId, CancellationToken cancellationToken = default);
    int GetActiveConsoleSessionId();
    nint GetUserToken(int sessionId);
    bool IsRunning { get; }

    /// <summary>
    /// Mendapatkan waktu sesi (fallback ke DateTime.UtcNow jika tidak diketahui).
    /// </summary>
    DateTime GetSessionTime(int sessionId);
}