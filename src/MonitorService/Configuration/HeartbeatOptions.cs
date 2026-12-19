using System.ComponentModel.DataAnnotations;

namespace MonitoringKantor.Service.Configuration;

/// <summary>
/// Konfigurasi heartbeat terstruktur Agen → Service untuk deteksi hang vs mati.
/// </summary>
public sealed class HeartbeatOptions
{
    public const string SectionName = "Service:Heartbeat";

    /// <summary>
    /// Interval default heartbeat Agen (detik). Default 15.
    /// </summary>
    [Range(1, 300)]
    public int IntervalSeconds { get; set; } = 15;

    /// <summary>
    /// Timeout watchdog sebelum Agen dianggap hang (detik). Default 45.
    /// </summary>
    [Range(1, 600)]
    public int TimeoutSeconds { get; set; } = 45;
}
