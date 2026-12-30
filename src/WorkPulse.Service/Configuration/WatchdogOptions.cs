using System.ComponentModel.DataAnnotations;

namespace WorkPulse.Service.Configuration;

/// <summary>
/// Opsi watchdog pemantauan liveness Agent.
/// </summary>
public sealed class WatchdogOptions
{
    [Range(1, 60)]
    public int LivenessCheckIntervalSeconds { get; set; } = 10;

    [Range(1, 60)]
    public int GracefulShutdownTimeoutSeconds { get; set; } = 10;

    public bool Enabled { get; set; } = true;
}