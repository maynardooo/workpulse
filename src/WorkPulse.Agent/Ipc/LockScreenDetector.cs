using System.Collections.Generic;

namespace WorkPulse.Agent.Ipc;

/// <summary>
/// Helper untuk mendeteksi aplikasi lock screen yang harus diabaikan oleh Agent.
/// Lock screen berarti layar terkunci, dan Agent tidak boleh melaporkannya sebagai foreground app ActiveApp.
/// </summary>
internal static class LockScreenDetector
{
    private static readonly HashSet<string> _lockScreenApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "LockApp.exe",                 // Lock screen standar Windows
        "ShellExperienceHost.exe",     // Lock screen Windows 10
        "WindowsShellExperienceHost.exe" // Lock screen Windows 11
    };

    /// <summary>
    /// Periksa apakah aplikasi yang diberikan adalah lock screen.
    /// </summary>
    public static bool IsLockScreenApp(string appName)
    {
        return !string.IsNullOrEmpty(appName) && _lockScreenApps.Contains(appName);
    }
}