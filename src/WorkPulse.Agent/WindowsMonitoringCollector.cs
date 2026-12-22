using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Threading;
using WorkPulse.Core.Domain;

namespace WorkPulse.Agent;

/// <summary>
/// Mengumpulkan observasi aktivitas lokal: foreground window, idle time,
/// dan sinyal meeting. Digunakan oleh WorkPulse Agent v2 (state-transition).
/// </summary>
public sealed class WindowsMonitoringCollector
{
    private const int CaptureTimeoutMilliseconds = 3000;

    // Jumlah kali capture melewati timeout (jaring pengaman untuk diagnostik).
    // Diakses dari satu thread (loop observasi), tidak perlu lock ekstra.
    public int CaptureTimeoutCount { get; private set; }

    // Track if we've already logged a "no foreground window" warning to avoid spam
    private bool _loggedNoForegroundWindowWarning;

    public ValueTask<AgentObservation> CaptureAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var now = DateTimeOffset.Now;
        now = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerSecond));

        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
        {
            // Temuan 3: Tidak ada foreground window (screen locked, screensaver, dll)
            // Ini adalah kegagalan capture yang DIHARAPKAN saat layar terkunci.
            // Kembalikan observasi dengan idle yang sangat tinggi dan app "LockedApp.exe"
            // untuk memberi tahu bahwa layar terkunci.
            // Jangan throw - itu akan memicu watchdog saat loop normal.

            if (!_loggedNoForegroundWindowWarning)
            {
                // Log sekali per episode (bukan tiap detik)
                _loggedNoForegroundWindowWarning = true;
            }

            // Return a special observation indicating screen is locked
            // Agent will report this as DesktopIdle with lock screen app info
            var lastInputStruct = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
            _ = GetLastInputInfo(ref lastInputStruct);
            var lockScreenIdle = unchecked((uint)(GetTickCount64() - lastInputStruct.Time));

            var lockedObs = new AgentObservation
            {
                Timestamp = now,
                App = "LockApp.exe", // Standard Windows lock screen app
                IdleFor = TimeSpan.FromMilliseconds(lockScreenIdle),
                WindowTitle = "Windows Lock Screen",
                MeetingSource = null
            };

            return new ValueTask<AgentObservation>(lockedObs);
        }

        // Reset warning flag when we successfully get a foreground window
        _loggedNoForegroundWindowWarning = false;

        _ = GetWindowThreadProcessId(hwnd, out var processId);
        string app;
        try
        {
            app = Process.GetProcessById((int)processId).ProcessName + ".exe";
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            throw new InvalidOperationException($"Proses foreground PID {processId} tidak dapat dibaca.", ex);
        }

        // Baca judul jendela via SendMessageTimeout agar tidak menggantung tanpa batas
        // saat target adalah jendela UWP/WinUI (mis. Calculator) yang tidak kooperatif.
        var title = ReadWindowTitleWithTimeout(hwnd, processId);

        var inputStruct = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        if (!GetLastInputInfo(ref inputStruct))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "GetLastInputInfo gagal membaca input terakhir.");

        var idleMs = unchecked((uint)(GetTickCount64() - inputStruct.Time));

        var obs = new AgentObservation
        {
            Timestamp = now,
            App = app,
            IdleFor = TimeSpan.FromMilliseconds(idleMs),
            WindowTitle = string.IsNullOrWhiteSpace(title) ? null : title,
            MeetingSource = null
        };

        return new ValueTask<AgentObservation>(obs);
    }

    /// <summary>
    /// Membaca judul jendela dengan <c>SendMessageTimeout</c> agar tidak deadlock
    /// saat jendela target (UWP/WinUI) tidak merespons <c>WM_GETTEXT</c>.
    /// </summary>
    private string ReadWindowTitleWithTimeout(IntPtr hwnd, uint processId)
    {
        var capacity = GetWindowTextLength(hwnd) + 1;
        var titleBuilder = new StringBuilder(Math.Max(capacity, 1));

        if (capacity <= 1)
            return string.Empty;

        var result = SendMessageTimeout(
            hwnd,
            WM_GETTEXT,
            titleBuilder.Capacity,
            titleBuilder,
            SMTO_ABORTIFHUNG | SMTO_BLOCK,
            CaptureTimeoutMilliseconds,
            out var _);

        if (result == IntPtr.Zero)
        {
            // Jendela tidak merespons dalam batas timeout (hung).
            // Interlocked.Increment tidak tersedia di sini karena instance method;
            // kita pakai field langsung (diakses satu thread loop observasi).
            CaptureTimeoutCount++;
            throw new Win32Exception(
                Marshal.GetLastWin32Error(),
                $"Gagal membaca judul jendela PID {processId} dalam {CaptureTimeoutMilliseconds} ms (jendela mungkin hung).");
        }

        return titleBuilder.ToString();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo { public uint Size; public uint Time; }

    private const int WM_GETTEXT = 0x000D;
    private const uint SMTO_ABORTIFHUNG = 0x0002;
    private const uint SMTO_BLOCK = 0x0000;

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextLength(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(
        IntPtr hWnd,
        int Msg,
        int wParam,
        StringBuilder lParam,
        uint fuFlags,
        uint uTimeout,
        out IntPtr lpdwResult);
    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LastInputInfo info);
    [DllImport("kernel32.dll")] private static extern ulong GetTickCount64();
}