using WorkPulse.Core.Domain;

namespace WorkPulse.Agent;

/// <summary>
/// Observasi yang dihasilkan Collector untuk dikirim ke Service via pipe.
/// </summary>
public sealed record AgentObservation
{
    public required DateTimeOffset Timestamp { get; init; }
    public required string App { get; init; }
    public required TimeSpan IdleFor { get; init; }
    public string? WindowTitle { get; init; }
    public string? MeetingSource { get; init; }
}