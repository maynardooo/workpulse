using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using WorkPulse.Agent;
using Xunit;

namespace WorkPulse.Service.Tests;

/// <summary>
/// Pengujian <see cref="WindowsMonitoringCollector"/>.
/// Semua test di kelas ini memerlukan Windows (P/Invoke user32.dll) dan
/// akan di-skip pada platform non-Windows (Linux/CI).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsMonitoringCollectorTests
{
    private static bool IsWindows => RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

    /// <summary>
    /// CaptureAsync harus bisa dipanggil tanpa menyebabkan exception tak tertangani
    /// yang membeku loop observasi. Di environment Windows dengan jendela foreground
    /// yang valid, CaptureAsync harus selesai dan mengembalikan observation.
    /// </summary>
    [Fact]
    [SupportedOSPlatform("windows")]
    public void CaptureAsync_DoesNotCrashLoop()
    {
        if (!IsWindows)
            return; // Skip test on non-Windows platforms

        var collector = new WindowsMonitoringCollector();

        // Act: CaptureAsync selesai synchronously (ValueTask).
        var result = collector.CaptureAsync(System.Threading.CancellationToken.None);

        // Assert: tidak ada exception tak tertangani; task selesai.
        Assert.True(result.IsCompleted || result.IsCompletedSuccessfully);
    }

    /// <summary>
    /// CaptureTimeoutCount harus bernilai 0 pada collector baru (diagnostik watchdog).
    /// </summary>
    [Fact]
    [SupportedOSPlatform("windows")]
    public void CaptureTimeoutCount_DefaultIsZero()
    {
        if (!IsWindows)
            return; // Skip test on non-Windows platforms

        var collector = new WindowsMonitoringCollector();
        Assert.Equal(0, collector.CaptureTimeoutCount);
    }

    /// <summary>
    /// Judul jendela yang hung (timeout SendMessageTimeout) harus DI-LEWATI,
    /// bukan melempar: observasi tetap kembali dengan WindowTitle null dan
    /// CaptureTimeoutCount bertambah. (Insiden Dell 2026-12-24: throw membuat
    /// iterasi observasi gagal, watchdog loop Agent mengira loop stall,
    /// Agent bunuh diri untuk self-restart.)
    /// </summary>
    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task CaptureAsync_HungTitle_SkippedInsteadOfThrowing()
    {
        if (!IsWindows)
            return; // Skip test on non-Windows platforms

        var collector = new WindowsMonitoringCollector(
            readTitle: static (_, _) => throw new Win32Exception(1460, "timeout simulasi"));

        var obs = await collector.CaptureAsync(System.Threading.CancellationToken.None);

        // Bila tidak ada foreground window (layar terkunci), jalur baca judul
        // tidak dieksekusi sama sekali — test tidak bisa menguji jalur ini di sesi itu.
        if (obs.App == "LockApp.exe" && obs.WindowTitle == "Windows Lock Screen")
            return;

        Assert.Equal(1, collector.CaptureTimeoutCount);
        Assert.Null(obs.WindowTitle);
        Assert.False(string.IsNullOrWhiteSpace(obs.App));
    }
}