using System.ComponentModel.DataAnnotations;

namespace WorkPulse.Service.Configuration;

/// <summary>
/// Konfigurasi heartbeat terstruktur Agen → Service untuk deteksi hang vs mati.
/// </summary>
public sealed class HeartbeatOptions
{
    public const string SectionName = "Service:Heartbeat";

    [Range(1, 300)]
    public int IntervalSeconds { get; set; } = 15;

    [Range(1, 600)]
    public int TimeoutSeconds { get; set; } = 45;
}