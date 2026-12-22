using System.Text.Json.Serialization;

namespace MonitoringKantor.Core.Domain;

public sealed record AgentObservation
{
    public required DateTimeOffset Timestamp { get; init; }
    public required string App { get; init; }
    public required TimeSpan IdleFor { get; init; }
    public MachineState? StateOverride { get; init; }
    public string? WindowTitle { get; init; }
    public string? Browser { get; init; }
    public string? Url { get; init; }
    public string? Title { get; init; }
    public string? Application { get; init; }
    public string? Document { get; init; }
    public string? MeetingSource { get; init; }
    public string? MeetingUrl { get; init; }

    /// <summary>
    /// Properti komputasi turunan dari <see cref="MeetingSource"/>, bukan bagian
    /// kontrak JSON yang dikirim Agen. Diabaikan saat serialisasi agar
    /// <see cref="AgentObservationStore.Validate"/> tidak menolak observasi
    /// karena field <c>is_meeting</c>/<c>activity_type</c> yang tidak ada
    /// dalam daftar izin.
    /// </summary>
    [JsonIgnore]
    public bool IsMeeting => !string.IsNullOrWhiteSpace(MeetingSource);

    /// <summary>
    /// Properti komputasi turunan dari properti lain, bukan bagian
    /// kontrak JSON. Diabaikan saat serialisasi (lihat <see cref="IsMeeting"/>).
    /// </summary>
    [JsonIgnore]
    public ActivityType ActivityType => IsMeeting ? ActivityType.Meeting
        : !string.IsNullOrWhiteSpace(Document) ? ActivityType.Document
        : !string.IsNullOrWhiteSpace(Url) ? ActivityType.BrowserTab
        : ActivityType.App;

    public MachineState ResolveState(MonitoringOptions options)
    {
        options.Validate();
        if (string.IsNullOrWhiteSpace(App)) throw new ArgumentException("Nama aplikasi wajib diisi.", nameof(App));
        if (IdleFor < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(IdleFor), "Durasi idle tidak boleh negatif.");
        return StateOverride ?? (IsMeeting || IdleFor < TimeSpan.FromMinutes(options.IdleThresholdMinutes)
            ? MachineState.Active : MachineState.Idle);
    }

    public bool HasSameActivity(AgentObservation other) =>
        App == other.App && StateOverride == other.StateOverride && WindowTitle == other.WindowTitle &&
        Browser == other.Browser && Url == other.Url && Title == other.Title &&
        Application == other.Application && Document == other.Document &&
        MeetingSource == other.MeetingSource && MeetingUrl == other.MeetingUrl;

    public AgentObservation Sanitize(bool privacyMode) => !privacyMode ? this : this with
    {
        WindowTitle = null,
        Url = null,
        Title = null,
        Document = null,
        MeetingUrl = null
    };

    public ActivityPeriod ToPeriod(DateTimeOffset end) => new()
    {
        Type = ActivityType,
        Start = Timestamp,
        End = end,
        App = App,
        WindowTitle = WindowTitle,
        Browser = Browser,
        Url = Url,
        Title = Title,
        Application = Application,
        Document = Document,
        MeetingSource = MeetingSource,
        MeetingUrl = MeetingUrl
    };
}
