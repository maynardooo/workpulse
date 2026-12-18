namespace MonitoringKantor.Core.Domain;

public sealed class MonitoringSnapshot
{
    public required DateOnly Date { get; init; }
    public required DateTimeOffset CapturedAt { get; init; }
    public required string Machine { get; init; }
    public required string User { get; init; }
    public required bool PrivacyMode { get; init; }
    public required int IdleThresholdMinutes { get; init; }
    public IReadOnlyList<StatePeriod> StatePeriods { get; init; } = [];
    public IReadOnlyList<ActivityPeriod> ActivityPeriods { get; init; } = [];
    public IReadOnlyList<SessionEvent> SessionEvents { get; init; } = [];
}
