using WorkPulse.Agent;
using Xunit;

namespace WorkPulse.Service.Tests;

/// <summary>
/// S-4 (bagian Agent) / WP-AGENT-012: file log Agent harus punya batas
/// ukuran — rotasi saat melewati batas + retensi menghapus file lama.
/// Berjalan di Linux: Serilog File sink murni .NET, tanpa API Windows.
/// </summary>
public sealed class AgentLoggingTests
{
    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wp-agentlog-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void DeleteTempDir(string dir)
    {
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort: file log kadang masih dipegang sink sesaat setelah Dispose.
        }
    }

    /// <summary>
    /// Inti S-4: tulis melewati batas 1 KB → Serilog memutar ke file
    /// baru (lebih dari satu file), dan tidak ada file yang melewati
    /// batas secara material (toleransi satu event terakhir).
    /// </summary>
    [Fact]
    public void CreateLogger_RollsOverWhenFileSizeLimitExceeded()
    {
        var dir = CreateTempDir();
        try
        {
            using (var logger = AgentLogging.CreateLogger(dir, fileSizeLimitBytes: 1024, retainedFileCountLimit: 30))
            {
                for (var i = 0; i < 200; i++)
                {
                    logger.Information("Baris log simulasi nomor {Index} dengan isi secukupnya agar file cepat penuh.", i);
                }
            }

            var files = Directory.GetFiles(dir, "agent-*.log");
            Assert.True(files.Length >= 2,
                $"Harus terjadi rotasi (≥2 file), tapi hanya ada {files.Length} file di {dir}.");
            foreach (var file in files)
            {
                var length = new FileInfo(file).Length;
                Assert.True(length <= 1024 + 512,
                    $"File {Path.GetFileName(file)} berukuran {length} B — melewati batas 1024 B + toleransi satu event.");
            }
        }
        finally
        {
            DeleteTempDir(dir);
        }
    }

    /// <summary>
    /// Retensi: dengan retainedFileCountLimit 3 dan banyak rotasi, file
    /// lama dihapus — jumlah file di disk tidak melewati batas.
    /// </summary>
    [Fact]
    public void CreateLogger_RetainedFileCountLimit_Enforced()
    {
        var dir = CreateTempDir();
        try
        {
            using (var logger = AgentLogging.CreateLogger(dir, fileSizeLimitBytes: 512, retainedFileCountLimit: 3))
            {
                for (var i = 0; i < 200; i++)
                {
                    logger.Information("Baris log simulasi nomor {Index} dengan isi secukupnya agar file cepat penuh.", i);
                }
            }

            var files = Directory.GetFiles(dir, "agent-*.log");
            Assert.True(files.Length >= 2, "Rotasi harus terjadi agar retensi teruji.");
            Assert.True(files.Length <= 3,
                $"Retensi dilanggar: {files.Length} file tersisa, batas 3.");
        }
        finally
        {
            DeleteTempDir(dir);
        }
    }

    /// <summary>
    /// Default produksi: 10 MB per file, 30 file dipertahankan
    /// (≈300 MB maksimum di disk — jauh di bawah ~750 MB/30 hari tanpa batas).
    /// </summary>
    [Fact]
    public void Defaults_AreBounded()
    {
        Assert.Equal(10L * 1024 * 1024, AgentLogging.DefaultFileSizeLimitBytes);
        Assert.Equal(30, AgentLogging.DefaultRetainedFileCountLimit);
    }
}
