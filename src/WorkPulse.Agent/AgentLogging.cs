using Serilog;
using Serilog.Events;

namespace WorkPulse.Agent;

/// <summary>
/// Konfigurasi logger file Agent (S-4 / WP-AGENT-012).
///
/// Batas ukuran per file: tanpa <c>fileSizeLimitBytes</c>, satu file log
/// harian tumbuh tanpa batas (teramati 19 MB/hari, 26–27 Des 2026 —
/// 55.825× warning idle + puluhan ribu baris "mulai capture"). Dengan
/// batas 10 MB + <c>rollOnFileSizeLimit</c>, Serilog memutar ke file
/// berurutan (<c>agent-20261227_001.log</c>, …) dan
/// <c>retainedFileCountLimit: 30</c> menghapus file terlama, jadi total
/// log di disk paling banyak ~30 × 10 MB ≈ 300 MB.
///
/// Dipisah dari top-level <c>Program.cs</c> agar konfigurasinya bisa
/// diuji (rotasi + retensi) dari WorkPulse.Service.Tests.
/// </summary>
public static class AgentLogging
{
    /// <summary>Batas ukuran satu file log Agent: 10 MB.</summary>
    public const long DefaultFileSizeLimitBytes = 10L * 1024 * 1024;

    /// <summary>Jumlah file log yang dipertahankan (harian + hasil rotasi ukuran).</summary>
    public const int DefaultRetainedFileCountLimit = 30;

    /// <summary>
    /// Bangun logger file Agent dengan rotasi harian + batas ukuran file.
    /// Mengembalikan <see cref="Serilog.Core.Logger"/> konkret (bukan <see cref="Serilog.ILogger"/>)
    /// agar pemanggil bisa <c>Dispose</c> (flush + tutup file) secara eksplisit.
    /// </summary>
    public static Serilog.Core.Logger CreateLogger(
        string logDirectory,
        long fileSizeLimitBytes = DefaultFileSizeLimitBytes,
        int retainedFileCountLimit = DefaultRetainedFileCountLimit)
    {
        return new LoggerConfiguration()
            .MinimumLevel.Information()
            .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
            .MinimumLevel.Override("System", LogEventLevel.Warning)
            .Enrich.FromLogContext()
            .WriteTo.File(
                Path.Combine(logDirectory, "agent-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: retainedFileCountLimit,
                fileSizeLimitBytes: fileSizeLimitBytes,
                rollOnFileSizeLimit: true,
                shared: true, // Allow multiple Agent instances (Service-launched and manual) to write to same log file
                outputTemplate: "[{Timestamp:yyyy-MM-dd HH:mm:ss.fff} {Level:u3}] {Message:lj}{NewLine}{Exception}")
            .CreateLogger();
    }
}
