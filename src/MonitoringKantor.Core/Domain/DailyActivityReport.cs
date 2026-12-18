namespace MonitoringKantor.Core.Domain;

public sealed class DailyActivityReport
{
    public required string SchemaVersion { get; init; }
    public required DateOnly Date { get; init; }
    public required DateTimeOffset GeneratedAt { get; init; }
    public required string Machine { get; init; }
    public required string User { get; init; }
    public required bool PrivacyMode { get; init; }
    public required int IdleThresholdMinutes { get; init; }
    public DateTimeOffset? BootTime { get; init; }
    public required DailySummary Summary { get; init; }
    public IReadOnlyList<SessionEvent> SessionEvents { get; init; } = [];
    public IReadOnlyList<StatePeriod> StatePeriods { get; init; } = [];
    public IReadOnlyList<ActivityPeriod> ActivityPeriods { get; init; } = [];
}

public sealed class DailySummary
{
    public required int ActiveSeconds { get; init; }
    public required int IdleSeconds { get; init; }
    public required int LockedSeconds { get; init; }
    public required int LoggedOutSeconds { get; init; }
    public required int OffSeconds { get; init; }
    public required int SleepSeconds { get; init; }
    public required int BootSeconds { get; init; }
    public required int MeetingSeconds { get; init; }
    public IReadOnlyList<AppTotal> TotalsByApp { get; init; } = [];
    public IReadOnlyList<UrlTotal> TotalsByUrl { get; init; } = [];
    public IReadOnlyList<DocumentTotal> TotalsByDocument { get; init; } = [];
}

public sealed record AppTotal(string App, int Seconds);
public sealed record UrlTotal(string Url, string Browser, int Seconds);
public sealed record DocumentTotal(string Document, string Application, int Seconds);

public sealed record DailyReportContext(string Machine, string User, bool PrivacyMode, DateTimeOffset? BootTime);

public sealed class MonitoringOptions
{
    public const int DefaultIdleThresholdMinutes = 15;
    public int IdleThresholdMinutes { get; init; } = DefaultIdleThresholdMinutes;

    public void Validate()
    {
        if (IdleThresholdMinutes <= 0)
            throw new ArgumentOutOfRangeException(nameof(IdleThresholdMinutes), "Ambang idle harus bilangan bulat positif dalam menit.");
    }
}
