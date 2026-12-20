namespace WorkPulse.Service.Session;

public sealed class SessionChangeEventArgs : EventArgs
{
    public required int SessionId { get; init; }
    public required SessionChangeReason Reason { get; init; }
    public required DateTime Timestamp { get; init; }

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

public enum SessionChangeReason
{
    Unknown = 0,
    Logon = 0x5,
    Logoff = 0x6,
    Lock = 0x7,
    Unlock = 0x8,
    RemoteControl = 0x9,
    ConsoleConnect = 0x1,
    ConsoleDisconnect = 0x2,
    RemoteConnect = 0x3,
    RemoteDisconnect = 0x4
}