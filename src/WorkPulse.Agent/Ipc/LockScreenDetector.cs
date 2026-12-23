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
        // Lock screen Windows 10/11: LockApp.exe. HANYA ini yang diblokir.
        // ShellExperienceHost.exe SENGAJA tidak ada di sini: proses itu meng-host
        // Start menu, Action Center, dan notifikasi — semuanya foreground app yang
        // sah dan harus dicatat, bukan lock screen.
        // "WindowsShellExperienceHost.exe" juga tidak ada: tidak ada proses Windows
        // dengan nama itu (nama prosesnya ShellExperienceHost.exe).
        "LockApp.exe"
    };

    /// <summary>
    /// Periksa apakah aplikasi yang diberikan adalah lock screen.
    /// </summary>
    public static bool IsLockScreenApp(string appName)
    {
        return !string.IsNullOrEmpty(appName) && _lockScreenApps.Contains(appName);
    }
}