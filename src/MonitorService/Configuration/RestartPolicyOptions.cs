using System.ComponentModel.DataAnnotations;

namespace MonitoringKantor.Service.Configuration;

/// <summary>
/// Kebijakan exponential backoff restart Agent.
/// </summary>
public sealed class RestartPolicyOptions
{
    /// <summary>
    /// Delay awal restart (ms). Default 5000 (5 detik).
    /// </summary>
    [Range(1000, 300000)]
    public int BaseDelayMs { get; set; } = 5000;

    /// <summary>
    /// Delay maksimum restart (ms). Default 300000 (5 menit).
    /// </summary>
    [Range(1000, 3600000)]
    public int MaxDelayMs { get; set; } = 300000;

    /// <summary>
    /// Maksimal percobaan restart per jam sliding window. Default 5.
    /// </summary>
    [Range(1, 50)]
    public int MaxAttemptsPerHour { get; set; } = 5;

    /// <summary>
    /// Faktor pengali backoff (exponential). Default 2.0.
    /// </summary>
    [Range(1.0, 10.0)]
    public double BackoffMultiplier { get; set; } = 2.0;

    /// <summary>
    /// Jitter acak (±persentase) untuk menghindari thundering herd. Default 0.1 (10%).
    /// </summary>
    [Range(0.0, 0.5)]
    public double JitterFactor { get; set; } = 0.1;
}