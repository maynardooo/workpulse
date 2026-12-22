using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using MonitoringKantor.Browser;
using MonitoringKantor.Core.Collection;
using MonitoringKantor.Core.Domain;

namespace MonitoringKantor.Agent;

[SupportedOSPlatform("windows")]
public sealed class WindowsMonitoringCollector : IMonitoringCollector
{
    private readonly WindowsMeetingSignalReader _meetingReader;
    private readonly BrowserObservationEnricher? _browserEnricher;

    public WindowsMonitoringCollector(WindowsMeetingSignalReader? meetingReader = null, BrowserStateCache? browserCache = null)
    {
        _meetingReader = meetingReader ?? new WindowsMeetingSignalReader();
        _browserEnricher = browserCache is null ? null : new BrowserObservationEnricher(browserCache);
    }

    public ValueTask<AgentObservation> CaptureAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero) throw new InvalidOperationException("Tidak ada jendela foreground yang dapat dibaca.");
        _ = GetWindowThreadProcessId(hwnd, out var processId);
        string app;
        try { app = Process.GetProcessById((int)processId).ProcessName + ".exe"; }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        { throw new InvalidOperationException($"Proses foreground PID {processId} tidak dapat dibaca.", ex); }

        var capacity = GetWindowTextLength(hwnd) + 1;
        var titleBuilder = new StringBuilder(Math.Max(capacity, 1));
        if (capacity > 1 && GetWindowText(hwnd, titleBuilder, capacity) == 0)
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"Gagal membaca judul jendela PID {processId}.");
        var title = titleBuilder.ToString();
        var input = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        if (!GetLastInputInfo(ref input))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "GetLastInputInfo gagal membaca input terakhir.");
        var idleMilliseconds = unchecked((uint)(GetTickCount64() - input.Time));
        var now = DateTimeOffset.Now;
        now = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerSecond));
        var hasDocument = OfficeDocumentParser.TryParse(app, title, out var application, out var document);
        var meeting = _meetingReader.ReadActiveSignal();
        var observation = new AgentObservation
        {
            Timestamp = now,
            App = meeting?.App ?? app,
            IdleFor = TimeSpan.FromMilliseconds(idleMilliseconds),
            WindowTitle = hasDocument || meeting is not null ? null : title,
            Application = hasDocument ? application : null,
            Document = hasDocument ? document : null,
            MeetingSource = meeting?.Source
        };
        return ValueTask.FromResult(_browserEnricher?.Enrich(observation) ?? observation);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo { public uint Size; public uint Time; }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextLength(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int maxCount);
    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LastInputInfo info);
    [DllImport("kernel32.dll")] private static extern ulong GetTickCount64();
}
