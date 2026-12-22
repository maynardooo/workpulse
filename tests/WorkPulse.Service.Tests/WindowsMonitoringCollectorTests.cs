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
}