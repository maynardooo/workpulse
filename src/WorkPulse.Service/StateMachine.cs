using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using WorkPulse.Core.Collection;
using WorkPulse.Core.Domain;
using WorkPulse.Core.Storage;
using WorkPulse.Service.IPC;

namespace WorkPulse.Service;

/// <summary>
/// Mesin state siklus hidup komputer (v2). Memiliki timeline state dan
/// menulis baris JSONL segera saat transisi terjadi.
///
/// Transisi yang dikelola:
/// - Boot → BootLoginScreen (saat service start)
/// - BootLoginScreen → state Agent (saat user logon, Agent melaporkan)
/// - ActiveApp ↔ DesktopIdle (berdasarkan idle dari Agent)
/// - Any → Locked (saat WTS_SESSION_LOCK)
/// - Locked → previous state (saat WTS_SESSION_UNLOCK)
/// - Any → SleepHibernate (saat PBT_APMSUSPEND)
/// - SleepHibernate → previous state (saat PBT_APMRESUMEAUTOMATIC)
/// - Any → Shutdown (saat SERVICE_CONTROL_PRESHUTDOWN/SHUTDOWN)
/// </summary>
public sealed class StateMachine : IDisposable, IStateTransitionHandler
{
    private readonly IJsonLStateWriter _writer;
    private readonly IClock _clock;
    private readonly ILogger<StateMachine> _logger;
    private readonly object _gate = new();

    private ComputerState _currentState;
    private DateTimeOffset _stateStart;
    private DateTimeOffset _dayStart;
    private string _currentApp = "SYSTEM";
    private string _currentTitle = "";
    private ComputerState? _stateBeforeLock;
    private ComputerState? _stateBeforeSleep;
    private bool _disposed;
    private bool _shutdownWritten;

    public StateMachine(
        IJsonLStateWriter writer,
        IClock clock,
        ILogger<StateMachine> logger)
    {
        _writer = writer ?? throw new ArgumentNullException(nameof(writer));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        // Mulai dengan BootLoginScreen; state akan diperbarui saat logon.
        var now = _clock.Now;
        _dayStart = new DateTimeOffset(now.Date, now.Offset);
        _currentState = ComputerState.BootLoginScreen;
        _stateStart = now;
        _currentApp = "SYSTEM";
        _currentTitle = "Windows Sign-in";
    }

    /// <summary>
    /// Mulai blok BOOT_LOGIN_SCREEN saat service start setelah boot.
    /// Dipanggil sekali saat inisialisasi StateMachine.
    /// </summary>
    public void StartBootLoginScreen()
    {
        lock (_gate)
        {
            _logger.LogInformation("StateMachine: memulai BOOT_LOGIN_SCREEN pada {Start:O}", _stateStart);
        }
    }

    /// <summary>
    /// Tangani logon pengguna: tutup BOOT_LOGIN_SCREEN, terima laporan Agent.
    /// State awal dari Agent ditetapkan melalui <see cref="ApplyAgentEvent"/>.
    /// </summary>
    public void OnUserLogon(DateTimeOffset logonTime)
    {
        lock (_gate)
        {
            CloseCurrent(logonTime, ComputerState.ActiveApp, "SYSTEM", "User Logon");
            _currentState = ComputerState.ActiveApp;
            _stateStart = logonTime;
            _currentApp = "SYSTEM";
            _currentTitle = "User Logon";
            _logger.LogInformation("StateMachine: user logon pada {Time:O}, state → ACTIVE_APP", logonTime);
        }
    }

    /// <summary>
    /// Terima event state dari Agent (app berubah, idle berubah, meeting berubah).
    /// Debounce 2 detik ditangani oleh Agent sebelum mengirim event ini.
    /// </summary>
    public void ApplyAgentEvent(DateTimeOffset timestamp, ComputerState state, string app, string title)
    {
        lock (_gate)
        {
            // Defense: abaikan transisi ActiveApp saat session LOCKED
            // Agent mungkin melaporkan lock screen sebagai foreground app
            if (_currentState == ComputerState.Locked && state == ComputerState.ActiveApp)
            {
                _logger.LogDebug(
                    "StateMachine: abaikan Agent event ActiveApp saat session LOCKED (app={App}), timestamp={Ts:O}",
                    app, timestamp);
                return;
            }

            if (timestamp < _stateStart)
            {
                var delta = (timestamp - _stateStart).Duration();
                _logger.LogWarning(
                    "StateMachine: timestamp Agent {Ts:O} lebih awal dari state start {Start:O} (delta={Delta}). state={State}, app={App}.",
                    timestamp, _stateStart, delta, _currentState, _currentApp);
                return;
            }

            CloseCurrent(timestamp, state, app, title);
            _currentState = state;
            _stateStart = timestamp;
            _currentApp = app;
            _currentTitle = title;

            _logger.LogDebug(
                "StateMachine: Agent event {State} app={App} title={Title} pada {Ts:O}",
                state, app, title, timestamp);
        }
    }

    /// <summary>
    /// Implementasi IStateTransitionHandler: dipanggil oleh pipe handler saat
    /// Agen mengirim event transisi state.
    /// </summary>
    public Task HandleAsync(StateTransitionEvent transitionEvent, CancellationToken cancellationToken = default)
    {
        ApplyAgentEvent(transitionEvent.Timestamp, transitionEvent.State, transitionEvent.App, transitionEvent.Title);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Tangani kunci layar: tutup blok terakhir, mulai LOCKED.
    /// </summary>
    public void OnScreenLocked(DateTimeOffset lockTime)
    {
        lock (_gate)
        {
            if (_currentState == ComputerState.Locked) return;
            _stateBeforeLock = _currentState;
            CloseCurrent(lockTime, ComputerState.Locked, "SYSTEM", "Lock Screen");
            _currentState = ComputerState.Locked;
            _stateStart = lockTime;
            _currentApp = "SYSTEM";
            _currentTitle = "Lock Screen";
            _logger.LogInformation("StateMachine: layar terkunci pada {Time:O}", lockTime);
        }
    }

    /// <summary>
    /// Tangani buka kunci: tutup LOCKED, kembalikan ke state sebelumnya.
    /// </summary>
    public void OnScreenUnlocked(DateTimeOffset unlockTime)
    {
        lock (_gate)
        {
            if (_currentState != ComputerState.Locked)
            {
                _logger.LogWarning(
                    "StateMachine: unlock saat state bukan LOCKED ({State}); diabaikan.",
                    _currentState);
                return;
            }

            var previous = _stateBeforeLock ?? ComputerState.ActiveApp;
            CloseCurrent(unlockTime, previous, "SYSTEM", "User Unlock");
            _currentState = previous;
            _stateStart = unlockTime;
            _currentApp = "SYSTEM";
            _currentTitle = "User Unlock";
            _stateBeforeLock = null;
            _logger.LogInformation("StateMachine: layar dibuka pada {Time:O}, state → {State}", unlockTime, previous);
        }
    }

    /// <summary>
    /// Tangani tidur: tutup blok terakhir, mulai SLEEP_HIBERNATE.
    /// </summary>
    public void OnSystemSleep(DateTimeOffset sleepTime)
    {
        lock (_gate)
        {
            if (_currentState == ComputerState.SleepHibernate) return;
            _stateBeforeSleep = _currentState;
            CloseCurrent(sleepTime, ComputerState.SleepHibernate, "SYSTEM", "System Sleep");
            _currentState = ComputerState.SleepHibernate;
            _stateStart = sleepTime;
            _currentApp = "SYSTEM";
            _currentTitle = "System Sleep";
            _logger.LogInformation("StateMachine: sistem tidur pada {Time:O}", sleepTime);
        }
    }

    /// <summary>
    /// Tangani bangun dari tidur: tutup SLEEP_HIBERNATE, kembali ke state sebelumnya.
    /// </summary>
    public void OnSystemWake(DateTimeOffset wakeTime)
    {
        lock (_gate)
        {
            if (_currentState != ComputerState.SleepHibernate)
            {
                _logger.LogWarning(
                    "StateMachine: wake saat state bukan SLEEP_HIBERNATE ({State}); diabaikan.",
                    _currentState);
                return;
            }

            var previous = _stateBeforeSleep ?? ComputerState.ActiveApp;
            CloseCurrent(wakeTime, previous, "SYSTEM", "System Wake");
            _currentState = previous;
            _stateStart = wakeTime;
            _currentApp = "SYSTEM";
            _currentTitle = "System Wake";
            _stateBeforeSleep = null;
            _logger.LogInformation("StateMachine: sistem bangun pada {Time:O}, state → {State}", wakeTime, previous);
        }
    }

    /// <summary>
    /// Tangani shutdown: tutup blok terakhir, tulis SHUTDOWN, tandai selesai.
    /// </summary>
    public async Task OnSystemShutdownAsync(DateTimeOffset shutdownTime, CancellationToken cancellationToken = default)
    {
        // Dapatkan info shutdown & tutup interval terakhir di dalam lock
        StateTransition? lastTransition = null;
        ComputerState finalState = ComputerState.BootLoginScreen;
        string finalApp = "SYSTEM";
        string finalTitle = "";

        lock (_gate)
        {
            if (_shutdownWritten) return;
            _shutdownWritten = true;

            // Tutup interval terakhir yang sedang terbuka (dari _stateStart ke shutdownTime)
            // Ini penting: sebelum shutdown, kita harus menulis apa yang sedang aktif
            if (shutdownTime > _stateStart)
            {
                lastTransition = StateTransition.Create(
                    _stateStart, shutdownTime, _currentState, _currentApp, _currentTitle);
                finalState = _currentState;
                finalApp = _currentApp;
                finalTitle = _currentTitle;

                // Reset state setelah menulis
                _currentState = ComputerState.Shutdown;
                _stateStart = shutdownTime;
                _currentApp = "SYSTEM";
                _currentTitle = "System Shutdown";
            }
            else
            {
                // Jika shutdownTime <= _stateStart, tidak ada interval yang aktif
                finalState = ComputerState.Shutdown;
                _stateStart = shutdownTime;
                _currentApp = "SYSTEM";
                _currentTitle = "System Shutdown";
            }
        }

        // Tulis interval terakhir jika ada (di luar lock, tidak menahan await)
        if (lastTransition != null)
        {
            await _writer.WriteTransitionAsync(lastTransition, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("StateMachine: interval terakhir ditulis sebelum SHUTDOWN: {State} {Start:O} → {End:O}",
                finalState, lastTransition.Start, lastTransition.End);
        }

        // Tulis marker SHUTDOWN dengan durasi 0 (penanda akhir hari)
        var shutdownTransition = StateTransition.Create(
            shutdownTime, shutdownTime, ComputerState.Shutdown, "SYSTEM", "System Shutdown");

        await _writer.WriteTransitionAsync(shutdownTransition, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("StateMachine: SHUTDOWN ditulis pada {Time:O}", shutdownTime);
    }

    /// <summary>
    /// Tutup blok state saat ini dan tulis baris JSONL.
    /// </summary>
    private void CloseCurrent(DateTimeOffset end, ComputerState nextState, string nextApp, string nextTitle)
    {
        if (end <= _stateStart)
        {
            // Log warning dengan detail untuk debugging inversi timestamp
            if (end < _stateStart)
            {
                _logger.LogWarning(
                    "StateMachine: INVERSI TIMESTAMP - end {End:O} lebih awal dari start {Start:O} (delta={Delta}). state={State}, app={App}. Ditolak penulisan JSONL.",
                    end, _stateStart, (end - _stateStart).Duration(), _currentState, _currentApp);
            }
            else
            {
                _logger.LogDebug(
                    "StateMachine: melewati periode nol (end <= start), tidak menulis transisi.");
            }
            return;
        }

        var transition = StateTransition.Create(
            _stateStart, end, _currentState, _currentApp, _currentTitle);

        // Tulis secara sinkron di dalam lock; penulisan segera (append + flush)
        _writer.WriteTransitionAsync(transition, CancellationToken.None).GetAwaiter().GetResult();

        _logger.LogDebug(
            "StateMachine: transisi {State} {Start:O} → {End:O} dur={Dur}s app={App}",
            _currentState, _stateStart, end, transition.Dur, _currentApp);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
    }
}