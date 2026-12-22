using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using MonitoringKantor.Service.Session;

namespace MonitoringKantor.Service.Session;

[SupportedOSPlatform("windows")]
internal sealed class SessionWindow : IDisposable
{
    private const string WindowClassName = "MonitoringKantorSessionWindow";
    private readonly Thread _windowThread;
    private readonly ManualResetEventSlim _windowReady = new(false);
    private nint _hwnd = nint.Zero;
    private bool _disposed;
    private readonly Action<int, SessionChangeReason> _onSessionChange;
    private WndProcDelegate? _wndProcDelegate;

    public SessionWindow(Action<int, SessionChangeReason> onSessionChange)
    {
        _onSessionChange = onSessionChange ?? throw new ArgumentNullException(nameof(onSessionChange));
        _windowThread = new Thread(RunMessageLoop) { IsBackground = true, Name = "SessionWindowThread" };
        _windowThread.SetApartmentState(ApartmentState.STA);
        _windowThread.Start();
        _windowReady.Wait(TimeSpan.FromSeconds(5));
        if (_hwnd == nint.Zero) throw new InvalidOperationException("Failed to create session window");
    }

    public nint Handle => _hwnd;

    private void RunMessageLoop()
    {
        try
        {
            _wndProcDelegate = WndProc;
            var wndProcPtr = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate);
            var wc = new WNDCLASSEX { cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(), lpfnWndProc = wndProcPtr, hInstance = GetModuleHandle(null), lpszClassName = WindowClassName };
            if (RegisterClassEx(ref wc) == 0)
            {
                // ERROR_CLASS_ALREADY_EXISTS (1410): class sudah didaftarkan oleh
                // SessionWindow sebelumnya dalam proses yang sama (class tidak pernah
                // di-unregister saat Dispose). Itu bukan error — pakai class yang ada.
                // Tanpa ini, SessionWindow kedua dalam satu proses (mis. DiSmokeTest
                // setelah test SessionTracker lain) selalu gagal.
                const int ErrorClassAlreadyExists = 1410;
                var err = Marshal.GetLastWin32Error();
                if (err != ErrorClassAlreadyExists) throw new InvalidOperationException($"RegisterClassEx failed: {err}");
            }
            _hwnd = CreateWindowEx(0, WindowClassName, "MonitoringKantorSessionWindow", 0, 0, 0, 0, 0, nint.Zero, nint.Zero, GetModuleHandle(null), nint.Zero);
            if (_hwnd == nint.Zero) throw new InvalidOperationException($"CreateWindowEx failed: {Marshal.GetLastWin32Error()}");
            if (!WtsApi.WTSRegisterSessionNotification(_hwnd, WtsApi.NOTIFY_FOR_ALL_SESSIONS)) throw new InvalidOperationException($"WTSRegisterSessionNotification failed: {Marshal.GetLastWin32Error()}");
            _windowReady.Set();
            MSG msg;
            while (GetMessage(out msg, nint.Zero, 0, 0)) { TranslateMessage(ref msg); DispatchMessage(ref msg); }
        }
        catch (Exception ex) { _windowReady.Set(); System.Diagnostics.Debug.WriteLine($"SessionWindow error: {ex}"); }
    }

    private nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        if (msg == WtsApi.WM_WTSSESSION_CHANGE) _onSessionChange((int)lParam, WtsApi.ToSessionChangeReason((int)wParam));
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_hwnd != nint.Zero) { PostThreadMessage(_windowThread.ManagedThreadId, 0x0012, nint.Zero, nint.Zero); _windowThread.Join(TimeSpan.FromSeconds(2)); }
    }

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern ushort RegisterClassEx([In] ref WNDCLASSEX lpwcx);
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern nint CreateWindowEx(uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle, int x, int y, int nWidth, int nHeight, nint hWndParent, nint hMenu, nint hInstance, nint lpParam);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool GetMessage(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool TranslateMessage([In] ref MSG lpMsg);
    [DllImport("user32.dll", SetLastError = true)] private static extern nint DispatchMessage([In] ref MSG lpMsg);
    [DllImport("user32.dll", SetLastError = true)] private static extern nint DefWindowProc(nint hWnd, uint uMsg, nint wParam, nint lParam);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool PostThreadMessage(int idThread, uint msg, nint wParam, nint lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Auto)] private static extern nint GetModuleHandle(string? lpModuleName);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct WNDCLASSEX { public uint cbSize; public uint style; public nint lpfnWndProc; public int cbClsExtra; public int cbWndExtra; public nint hInstance; public nint hIcon; public nint hCursor; public nint hbrBackground; public string? lpszMenuName; public string lpszClassName; public nint hIconSm; }
    [StructLayout(LayoutKind.Sequential)] private struct MSG { public nint hwnd; public uint message; public nint wParam; public nint lParam; public uint time; public POINT pt; }
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int x; public int y; }
    private delegate nint WndProcDelegate(nint hwnd, uint msg, nint wParam, nint lParam);
}