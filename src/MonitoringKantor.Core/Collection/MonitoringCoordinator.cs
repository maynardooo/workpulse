using MonitoringKantor.Core.Domain;
using MonitoringKantor.Core.Storage;

namespace MonitoringKantor.Core.Collection;

public sealed class MonitoringCoordinator
{
    private readonly DailyReportContext _context;
    private readonly MonitoringOptions _options;
    private readonly IDailyReportStore _store;
    private readonly List<StatePeriod> _states = [];
    private readonly List<ActivityPeriod> _activities = [];
    private readonly List<SessionEvent> _sessionEvents = [];
    private DateOnly _date;
    private DateTimeOffset _dayStart;
    private DateTimeOffset _stateStart;
    private DateTimeOffset _activityStart;
    private MachineState _state;
    private AgentObservation? _lastObservation;
    private DateTimeOffset _lastTimestamp;

    public MonitoringCoordinator(DailyReportContext context, MonitoringOptions options, IDailyReportStore store)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _options.Validate();
        _store = store ?? throw new ArgumentNullException(nameof(store));
        if (string.IsNullOrWhiteSpace(context.Machine) || string.IsNullOrWhiteSpace(context.User))
            throw new ArgumentException("Nama PC dan username wajib diisi.", nameof(context));
    }

    public async Task ProcessAsync(AgentObservation observation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(observation);
        if (observation.Timestamp.Ticks % TimeSpan.TicksPerSecond != 0)
            throw new ArgumentException("Timestamp observasi harus beresolusi detik penuh.", nameof(observation));
        if (_lastObservation is not null && observation.Timestamp < _lastTimestamp)
            throw new InvalidOperationException($"Timestamp mundur: {_lastTimestamp:O} menjadi {observation.Timestamp:O}.");
        var sanitized = observation.Sanitize(_context.PrivacyMode);
        var nextState = sanitized.ResolveState(_options);
        if (_lastObservation is null) Initialize(sanitized.Timestamp);

        while (sanitized.Timestamp >= _dayStart.AddDays(1))
        {
            var midnight = _dayStart.AddDays(1);
            CloseOpenPeriods(midnight);
            var report = DailyReportFactory.Create(_date, sanitized.Timestamp, _context, _options,
                _sessionEvents, _states, _activities);
            await _store.WriteAsync(report, cancellationToken).ConfigureAwait(false);
            StartNextDay(midnight);
        }

        Apply(sanitized, nextState);
        _lastTimestamp = sanitized.Timestamp;
    }

    public void AddSessionEvent(SessionEvent sessionEvent)
    {
        ArgumentNullException.ThrowIfNull(sessionEvent);
        if (_lastObservation is null) throw new InvalidOperationException("Observasi pertama harus dicatat sebelum event sesi.");
        if (sessionEvent.Time < _lastTimestamp) throw new InvalidOperationException("Event sesi tidak boleh lebih lama dari observasi terakhir.");
        if (DateOnly.FromDateTime(sessionEvent.Time.DateTime) != _date)
            throw new InvalidOperationException("Event sesi harus diproses pada hari aktif melalui rollover observasi.");
        _sessionEvents.Add(sessionEvent);
    }

    public MonitoringSnapshot CreateSnapshot(DateTimeOffset capturedAt)
    {
        if (_lastObservation is null) throw new InvalidOperationException("Belum ada observasi untuk snapshot.");
        if (capturedAt < _lastTimestamp || capturedAt >= _dayStart.AddDays(1))
            throw new ArgumentOutOfRangeException(nameof(capturedAt), "Snapshot harus berada setelah observasi terakhir dan pada hari aktif.");
        var states = _states.ToList();
        var activities = _activities.ToList();
        AddState(states, capturedAt);
        if (_state == MachineState.Active) AddActivity(activities, capturedAt);
        return new MonitoringSnapshot
        {
            Date = _date,
            CapturedAt = capturedAt,
            Machine = _context.Machine,
            User = _context.User,
            PrivacyMode = _context.PrivacyMode,
            IdleThresholdMinutes = _options.IdleThresholdMinutes,
            StatePeriods = states,
            ActivityPeriods = activities,
            SessionEvents = _sessionEvents.ToArray()
        };
    }

    private void Initialize(DateTimeOffset timestamp)
    {
        _date = DateOnly.FromDateTime(timestamp.DateTime);
        _dayStart = new DateTimeOffset(timestamp.Date, timestamp.Offset);
        _state = MachineState.Off;
        _stateStart = _activityStart = _dayStart;
        _lastTimestamp = timestamp;
    }

    private void Apply(AgentObservation observation, MachineState nextState)
    {
        if (_lastObservation is null)
        {
            AddState(_states, observation.Timestamp);
            _state = nextState;
            _stateStart = _activityStart = observation.Timestamp;
            _lastObservation = observation;
            return;
        }
        var sameState = nextState == _state;
        var sameActivity = _lastObservation.HasSameActivity(observation);
        if (sameState && sameActivity)
        {
            _lastObservation = observation with { Timestamp = _lastObservation.Timestamp };
            return;
        }
        if (observation.Timestamp == _lastTimestamp)
            throw new InvalidOperationException("Perubahan observasi pada timestamp yang sama menghasilkan periode nol.");
        CloseOpenPeriods(observation.Timestamp);
        _state = nextState;
        _stateStart = _activityStart = observation.Timestamp;
        _lastObservation = observation;
    }

    private void CloseOpenPeriods(DateTimeOffset end)
    {
        AddState(_states, end);
        if (_state == MachineState.Active) AddActivity(_activities, end);
    }

    private void AddState(List<StatePeriod> target, DateTimeOffset end)
    {
        if (end > _stateStart) target.Add(new StatePeriod(_state, _stateStart, end));
    }

    private void AddActivity(List<ActivityPeriod> target, DateTimeOffset end)
    {
        if (_lastObservation is not null && end > _activityStart)
            target.Add((_lastObservation with { Timestamp = _activityStart }).ToPeriod(end));
    }

    private void StartNextDay(DateTimeOffset midnight)
    {
        _date = _date.AddDays(1);
        _dayStart = _stateStart = _activityStart = midnight;
        _states.Clear();
        _activities.Clear();
        _sessionEvents.Clear();
    }
}

