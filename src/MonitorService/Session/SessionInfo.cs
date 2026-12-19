using System.Security.Principal;

namespace MonitoringKantor.Service.Session;

/// <summary>
/// Informasi sesi Windows pengguna.
/// </summary>
public sealed record SessionInfo
{
    /// <summary>
    /// Session ID (WTS session ID).
    /// </summary>
    public required int SessionId { get; init; }

    /// <summary>
    /// Security Identifier (SID) pengguna.
    /// </summary>
    public required string UserSid { get; init; }

    /// <summary>
    /// Nama pengguna (domain\username atau username).
    /// </summary>
    public required string UserName { get; init; }

    /// <summary>
    /// Status sesi (WTS_CONNECTSTATE_CLASS).
    /// </summary>
    public required SessionState State { get; init; }

    /// <summary>
    /// Apakah ini console session (physical monitor/keyboard).
    /// </summary>
    public required bool IsConsole { get; init; }

    /// <summary>
    /// Waktu sesi dibuat/login.
    /// </summary>
    public required DateTime LogonTime { get; init; }

    /// <summary>
    /// Token handle untuk CreateProcessAsUser (harus di-CloseHandle setelah pakai).
    /// </summary>
    public nint UserToken { get; init; }

    /// <summary>
    /// Membuat SessionInfo dari data WTS.
    /// </summary>
    public static SessionInfo Create(int sessionId, string userSid, string userName, SessionState state, bool isConsole, DateTime logonTime, nint userToken = 0)
    {
        return new SessionInfo
        {
            SessionId = sessionId,
            UserSid = userSid,
            UserName = userName,
            State = state,
            IsConsole = isConsole,
            LogonTime = logonTime,
            UserToken = userToken
        };
    }
}

/// <summary>
/// Status koneksi sesi Windows (subset WTS_CONNECTSTATE_CLASS).
/// </summary>
public enum SessionState
{
    /// <summary>Unknown/undefined.</summary>
    Unknown = 0,

    /// <summary>User logged on to WinStation.</summary>
    Active = 1,

    /// <summary>WinStation connected to client.</summary>
    Connected = 2,

    /// <summary>WinStation in the process of connecting.</summary>
    ConnectQuery = 3,

    /// <summary>User logged off from WinStation.</summary>
    Disconnected = 4,

    /// <summary>WinStation is idle.</summary>
    Idle = 5,

    /// <summary>WinStation is listening for connection.</summary>
    Listen = 6,

    /// <summary>WinStation is being reset.</summary>
    Reset = 7,

    /// <summary>WinStation is down due to error.</summary>
    Down = 8,

    /// <summary>WinStation is initializing.</summary>
    Init = 9
}