using System.ComponentModel.DataAnnotations;

namespace MonitoringKantor.Service.Configuration;

/// <summary>
/// Opsi watchdog pemantauan liveness Agent.
/// </summary>
public sealed class WatchdogOptions
{
    /// <summary>
    /// Interval cek liveness (detik). Default 10.
    /// </summary>
    [Range(1, 60)]
    public int LivenessCheckIntervalSeconds { get; set; } = 10;

    /// <summary>
    /// Timeout graceful shutdown Agent (detik) sebelum paksa terminate. Default 10.
    /// </summary>
    [Range(1, 60)]
    public int GracefulShutdownTimeoutSeconds { get; set; } = 10;

    /// <summary>
    /// Apakah watchdog aktif. Default true.
    /// </summary>
    public bool Enabled { get; set; } = true;
}