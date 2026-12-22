namespace MonitoringKantor.Core.Domain;

public static class DailyReportFactory
{
    public static DailyActivityReport Create(
        DateOnly date, DateTimeOffset generatedAt, DailyReportContext context,
        MonitoringOptions options, IEnumerable<SessionEvent> sessionEvents,
        IEnumerable<StatePeriod> statePeriods, IEnumerable<ActivityPeriod> activityPeriods)
    {
        options.Validate();
        var states = statePeriods.ToArray();
        var activities = activityPeriods.ToArray();
        var report = new DailyActivityReport
        {
            SchemaVersion = "1.0",
            Date = date,
            GeneratedAt = generatedAt,
            Machine = context.Machine,
            User = context.User,
            PrivacyMode = context.PrivacyMode,
            IdleThresholdMinutes = options.IdleThresholdMinutes,
            BootTime = context.BootTime,
            SessionEvents = sessionEvents.ToArray(),
            StatePeriods = states,
            ActivityPeriods = activities,
            Summary = CreateSummary(states, activities, context.PrivacyMode)
        };
        DailyReportValidator.ValidateAndThrow(report);
        return report;
    }

    internal static DailySummary CreateSummary(
        IReadOnlyCollection<StatePeriod> states, IReadOnlyCollection<ActivityPeriod> activities, bool privacyMode)
    {
        int State(MachineState type) => states.Where(x => x.Type == type).Sum(x => x.DurationSeconds);
        return new DailySummary
        {
            ActiveSeconds = State(MachineState.Active),
            IdleSeconds = State(MachineState.Idle),
            LockedSeconds = State(MachineState.Locked),
            LoggedOutSeconds = State(MachineState.LoggedOut),
            OffSeconds = State(MachineState.Off),
            SleepSeconds = State(MachineState.Sleep),
            BootSeconds = State(MachineState.Boot),
            MeetingSeconds = activities.Where(x => x.Type == ActivityType.Meeting).Sum(x => x.DurationSeconds),
            TotalsByApp = activities.GroupBy(x => x.App)
                .Select(x => new AppTotal(x.Key, x.Sum(y => y.DurationSeconds))).ToArray(),
            TotalsByUrl = privacyMode ? [] : activities
                .Where(x => x.Url is not null && x.Browser is not null)
                .GroupBy(x => (x.Url!, x.Browser!))
                .Select(x => new UrlTotal(x.Key.Item1, x.Key.Item2, x.Sum(y => y.DurationSeconds))).ToArray(),
            TotalsByDocument = privacyMode ? [] : activities
                .Where(x => x.Type == ActivityType.Document && x.Document is not null && x.Application is not null)
                .GroupBy(x => (x.Document!, x.Application!))
                .Select(x => new DocumentTotal(x.Key.Item1, x.Key.Item2, x.Sum(y => y.DurationSeconds))).ToArray()
        };
    }
}
