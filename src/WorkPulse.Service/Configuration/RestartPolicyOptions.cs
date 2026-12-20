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
}