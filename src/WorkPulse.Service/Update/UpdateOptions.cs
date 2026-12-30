using System.ComponentModel.DataAnnotations;

namespace WorkPulse.Service.Update;

/// <summary>
/// Konfigurasi update Agent dari server (Fase 3.3).
/// </summary>
public sealed class UpdateOptions
{
    public const string SectionName = "Update";

    /// <summary>Update Agent aktif atau tidak. Default true.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Seberapa sering <c>UpdateWorker</c> menguras antrean penanda update
    /// (detik). Default 30 — sama dengan cadence <c>RefreshConfigAsync</c>.
    /// </summary>
    [Range(10, 3600)]
    public int CheckIntervalSeconds { get; set; } = 30;

    /// <summary>
    /// Batas tunggu heartbeat Agent baru setelah diluncurkan (detik).
    /// Default 60. Lewat dari ini update dianggap gagal → rollback otomatis.
    /// </summary>
    [Range(5, 300)]
    public int VerifyTimeoutSeconds { get; set; } = 60;

    /// <summary>
    /// Direktori paket update + backup rollback.
    /// Default <c>C:\ProgramData\WorkPulse\Updates\</c>.
    /// </summary>
    public string UpdatesDirectory { get; set; } = @"C:\ProgramData\WorkPulse\Updates\";
}
