namespace MonitoringKantor.Service.Session;

/// <summary>
/// Event args untuk perubahan sesi Windows (WM_WTSSESSION_CHANGE).
/// </summary>
public sealed class SessionChangeEventArgs : EventArgs
{
    /// <summary>
    /// Session ID yang berubah.
    /// </summary>
    public required int SessionId { get; init; }

    /// <summary>
    /// Jenis perubahan sesi (WTS_SESSION_CHANGE reason codes).
    /// </summary>
    public required SessionChangeReason Reason { get; init; }

    /// <summary>
    /// Waktu event terjadi (UTC).
    /// </summary>
    public required DateTime Timestamp { get; init; }

    /// <summary>
    /// Membuat event args baru.
    /// </summary>
    public static SessionChangeEventArgs Create(int sessionId, SessionChangeReason reason)
    {
        return new SessionChangeEventArgs
        {
            SessionId = sessionId,
            Reason = reason,
            Timestamp = DateTime.UtcNow
        };
    }
}

/// <summary>
/// Alasan perubahan sesi (subset WM_WTSSESSION_CHANGE wParam values).
/// </summary>
public enum SessionChangeReason
{
    /// <summary>Unknown.</summary>
    Unknown = 0,

    /// <summary>User logged on (WTS_SESSION_LOGON = 0x5).</summary>
    Logon = 0x5,

    /// <summary>User logged off (WTS_SESSION_LOGOFF = 0x6).</summary>
    Logoff = 0x6,

    /// <summary>Session locked (WTS_SESSION_LOCK = 0x7).</summary>
    Lock = 0x7,

    /// <summary>Session unlocked (WTS_SESSION_UNLOCK = 0x8).</summary>
    Unlock = 0x8,

    /// <summary>Remote control started (WTS_SESSION_REMOTE_CONTROL = 0x9).</summary>
    RemoteControl = 0x9,

    /// <summary>Console connected (WTS_CONSOLE_CONNECT = 0x1).</summary>
    ConsoleConnect = 0x1,

    /// <summary>Console disconnected (WTS_CONSOLE_DISCONNECT = 0x2).</summary>
    ConsoleDisconnect = 0x2,

    /// <summary>Remote connected (WTS_REMOTE_CONNECT = 0x3).</summary>
    RemoteConnect = 0x3,

    /// <summary>Remote disconnected (WTS_REMOTE_DISCONNECT = 0x4).</summary>
    RemoteDisconnect = 0x4
}