using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using WorkPulse.Service.Session;

namespace WorkPulse.Service.Session;

[SupportedOSPlatform("windows")]
internal static class WtsApi
{
    public const int NOTIFY_FOR_THIS_SESSION = 0;
    public const int NOTIFY_FOR_ALL_SESSIONS = 1;
    public const int WM_WTSSESSION_CHANGE = 0x02B1;

    public enum WtsConnectState { WTSActive = 0, WTSConnected = 1, WTSConnectQuery = 2, WTSShadow = 3, WTSDisconnected = 4, WTSIdle = 5, WTSListen = 6, WTSReset = 7, WTSDown = 8, WTSInit = 9 }
    public const int WTS_SESSION_LOGON = 0x5, WTS_SESSION_LOGOFF = 0x6, WTS_SESSION_LOCK = 0x7, WTS_SESSION_UNLOCK = 0x8, WTS_SESSION_REMOTE_CONTROL = 0x9;
    public const int WTS_CONSOLE_CONNECT = 0x1, WTS_CONSOLE_DISCONNECT = 0x2, WTS_REMOTE_CONNECT = 0x3, WTS_REMOTE_DISCONNECT = 0x4;

    public enum WtsInfoClass { WTSUserName = 5, WTSDomainName = 7, WTSConnectState = 8, WTSLogonTime = 18, WTSSessionId = 4, WTSWinStationName = 6 }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct WtsSessionInfo { public int SessionId; [MarshalAs(UnmanagedType.LPWStr)] public string? WinStationName; public WtsConnectState State; }

    [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool WTSRegisterSessionNotification(IntPtr hWnd, int dwFlags);

    [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool WTSUnRegisterSessionNotification(IntPtr hWnd);

    [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool WTSQueryUserToken(int sessionId, out nint phToken);

    [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool WTSEnumerateSessions(IntPtr hServer, int reserved, int version, out nint ppSessionInfo, out int pCount);

    [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern void WTSFreeMemory(nint pMemory);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern int WTSGetActiveConsoleSessionId();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CloseHandle(nint hObject);

    [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool WTSQuerySessionInformation(IntPtr hServer, int sessionId, WtsInfoClass wtsInfoClass, out nint ppBuffer, out int pBytesReturned);

    public static SessionState ToSessionState(WtsConnectState state) => state switch
    {
        WtsConnectState.WTSActive => SessionState.Active,
        WtsConnectState.WTSConnected => SessionState.Connected,
        WtsConnectState.WTSConnectQuery => SessionState.ConnectQuery,
        WtsConnectState.WTSDisconnected => SessionState.Disconnected,
        WtsConnectState.WTSIdle => SessionState.Idle,
        WtsConnectState.WTSListen => SessionState.Listen,
        WtsConnectState.WTSReset => SessionState.Reset,
        WtsConnectState.WTSDown => SessionState.Down,
        WtsConnectState.WTSInit => SessionState.Init,
        _ => SessionState.Unknown
    };

    public static SessionChangeReason ToSessionChangeReason(int reason) => reason switch
    {
        WTS_SESSION_LOGON => SessionChangeReason.Logon,
        WTS_SESSION_LOGOFF => SessionChangeReason.Logoff,
        WTS_SESSION_LOCK => SessionChangeReason.Lock,
        WTS_SESSION_UNLOCK => SessionChangeReason.Unlock,
        WTS_SESSION_REMOTE_CONTROL => SessionChangeReason.RemoteControl,
        WTS_CONSOLE_CONNECT => SessionChangeReason.ConsoleConnect,
        WTS_CONSOLE_DISCONNECT => SessionChangeReason.ConsoleDisconnect,
        WTS_REMOTE_CONNECT => SessionChangeReason.RemoteConnect,
        WTS_REMOTE_DISCONNECT => SessionChangeReason.RemoteDisconnect,
        _ => SessionChangeReason.Unknown
    };

    public static (string UserName, string DomainName, WtsConnectState ConnectState, DateTime LogonTime)? GetSessionInfo(int sessionId)
    {
        if (!WTSQuerySessionInformation(IntPtr.Zero, sessionId, WtsInfoClass.WTSUserName, out var userNamePtr, out _)) return null;
        var userName = Marshal.PtrToStringUni(userNamePtr) ?? string.Empty; WTSFreeMemory(userNamePtr);
        if (!WTSQuerySessionInformation(IntPtr.Zero, sessionId, WtsInfoClass.WTSDomainName, out var domainNamePtr, out _)) return null;
        var domainName = Marshal.PtrToStringUni(domainNamePtr) ?? string.Empty; WTSFreeMemory(domainNamePtr);
        if (!WTSQuerySessionInformation(IntPtr.Zero, sessionId, WtsInfoClass.WTSConnectState, out var statePtr, out _)) return null;
        var state = (WtsConnectState)Marshal.ReadInt32(statePtr); WTSFreeMemory(statePtr);

        DateTime logonTime;
        if (!WTSQuerySessionInformation(IntPtr.Zero, sessionId, WtsInfoClass.WTSLogonTime, out var logonTimePtr, out _))
        {
            logonTime = DateTime.UtcNow;
        }
        else
        {
            var raw = Marshal.ReadInt64(logonTimePtr);
            WTSFreeMemory(logonTimePtr);
            logonTime = raw == 0 ? DateTime.UtcNow : DateTime.FromFileTimeUtc(raw);
        }

        return (userName, domainName, state, logonTime);
    }

    public static List<WtsSessionInfo> EnumerateSessions()
    {
        var result = new List<WtsSessionInfo>();
        if (!WTSEnumerateSessions(IntPtr.Zero, 0, 1, out var ppSessionInfo, out var count)) return result;
        try
        {
            var ptr = ppSessionInfo;
            for (int i = 0; i < count; i++)
            {
                result.Add(Marshal.PtrToStructure<WtsSessionInfo>(ptr));
                ptr = nint.Add(ptr, Marshal.SizeOf<WtsSessionInfo>());
            }
        }
        finally { WTSFreeMemory(ppSessionInfo); }
        return result;
    }
}