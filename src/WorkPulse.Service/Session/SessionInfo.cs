using System.Security.Principal;

namespace WorkPulse.Service.Session;

public sealed record SessionInfo
{
    public required int SessionId { get; init; }
    public required string UserSid { get; init; }
    public required string UserName { get; init; }
    public required SessionState State { get; init; }
    public required bool IsConsole { get; init; }
    public required DateTime LogonTime { get; init; }
    public nint UserToken { get; init; }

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

public enum SessionState
{
    Unknown = 0,
    Active = 1,
    Connected = 2,
    ConnectQuery = 3,
    Disconnected = 4,
    Idle = 5,
    Listen = 6,
    Reset = 7,
    Down = 8,
    Init = 9
}