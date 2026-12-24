using System.ComponentModel.DataAnnotations;

namespace WorkPulse.Service.Configuration;

/// <summary>
/// Kebijakan restart Agent dengan exponential backoff.
/// </summary>
public sealed class RestartPolicyOptions
{
    [Range(1, 300)]
    public int BaseDelaySeconds { get; set; } = 5;

    [Range(1, 3600)]
    public int MaxDelaySeconds { get; set; } = 300;

    [Range(1, 100)]
    public int MaxAttemptsPerHour { get; set; } = 5;

    /// <summary>
    /// Jeda (detik) sebelum watchdog boleh mencoba restart lagi setelah cap
    /// percobaan/jam tercapai. Cap BUKAN kondisi berhenti: setelah cap,
    /// watchdog beralih ke retry cooldown panjang dan mencoba lagi selamanya
    /// (hard fallback) — cap hanya ambang untuk mengganti mode retry dan
    /// mencatat satu log Critical per episode.
    /// </summary>
    [Range(60, 3600)]
    public int CooldownAfterCapSeconds { get; set; } = 900;
}