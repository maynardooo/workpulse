using System.ComponentModel.DataAnnotations;

namespace MonitoringKantor.Service.Configuration;

/// <summary>
/// Kebijakan retensi dan penghapusan file JSON harian lama.
/// </summary>
public sealed class RetentionOptions
{
    public const string SectionName = "Service:Retention";

    /// <summary>
    /// Umur maksimum file JSON harian (hari). File lebih lama dari nilai ini dihapus.
    /// </summary>
    [Range(1, 3650)]
    public int RetentionDays { get; set; } = 365;

    /// <summary>
    /// Apakah retensi aktif. Default true.
    /// </summary>
    public bool Enabled { get; set; } = true;
}
