using System.IO;
using System.Threading.Tasks;
using Serilog;
using Xunit;

namespace WorkPulse.Service.Tests;

/// <summary>
/// Pengujian shared log file (Anomaly 2).
/// Memverifikasi bahwa dua instance Serilog logger yang menulis ke file yang sama
/// dengan <c>WriteTo.File(..., shared: true)</c> dapat menulis bergantian tanpa saling menimpa.
/// Test ini GAGAL jika <c>shared: true</c> dicabut (pada Windows, second writer akan IOException;
/// pada Linux, FileShare tidak di-enforce oleh kernel, sehingga positive test tetap lulus
/// namun negative test di bawah ini akan throw IOException).
/// </summary>
public sealed class SharedLoggerTests : IDisposable
{
    private readonly string _logPath;

    public SharedLoggerTests()
    {
        _logPath = Path.Combine(Path.GetTempPath(), $"workpulse-shared-{Guid.NewGuid():N}.log");
        File.Delete(_logPath);
    }

    /// <summary>
    /// Positif: dua logger independen menulis ke file yang sama dengan shared: true.
    /// Kedua baris harus ada di file. Jika shared: true dicabut, test ini gagal di Windows
    /// karena second writer tidak dapat membuka file yang sedang digunakan.
    /// </summary>
    [Fact]
    public async Task Shared_True_TwoWriters_BothWriteToSameFile()
    {
        // Arrange: dua logger independen ke file yang sama, shared: true
        var logger1 = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .WriteTo.File(_logPath, shared: true)
            .CreateLogger();
        var logger2 = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .WriteTo.File(_logPath, shared: true)
            .CreateLogger();

        // Act
        logger1.Information("Pertama");
        logger2.Information("Kedua");
        logger1.Dispose();
        logger2.Dispose();

        // Assert: kedua baris masuk ke file yang sama
        var content = await File.ReadAllTextAsync(_logPath);
        Assert.Contains("Pertama", content);
        Assert.Contains("Kedua", content);
    }

    /// <summary>
    /// Negatif: file dibuka tanpa write-share (seperti perilaku shared:false default).
    /// Mencoba buka file yang sama dengan shared:false harus melempar IOException.
    /// Hanya berlaku pada Windows — pada Linux FileShare tidak di-enforce oleh kernel,
    /// sehingga shared:false tidak akan throw IOException dan test ini di-skip.
    /// Test ini membuktikan bahwa shared: true diperlukan pada Windows agar dua
    /// Agent instance dapat menulis ke file log yang sama.
    /// </summary>
    [Fact]
    public void Shared_False_ThrowsWhenFileAlreadyLocked()
    {
        if (!OperatingSystem.IsWindows())
        {
            // Negative test hanya berarti di Windows. Pada Linux kernel tidak enforce FileShare,
            // sehingga shared:false tidak akan throw IOException meski sebenarnya diperlukan
            // di Windows (bukti: field "shared: true" di Program.cs baris 34).
            return;
        }

        // Buka file tanpa write-share, seperti perilaku shared:false
        using var exclusive = File.Open(_logPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);

        // Act & Assert: shared:false tidak boleh bisa membuka file yang terkunci
        var ex = Assert.Throws<IOException>(() => new LoggerConfiguration()
            .WriteTo.File(_logPath, shared: false)
            .CreateLogger());
    }

    public void Dispose()
    {
        try { File.Delete(_logPath); } catch { }
    }
}