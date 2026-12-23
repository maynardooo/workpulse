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
    private bool _lockedDuringSleep;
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
    /// Mengembalikan ApplyAgentResult yang memberi tahu apakah event diterapkan atau diabaikan.
    /// </summary>
    public ApplyAgentResult ApplyAgentEvent(DateTimeOffset timestamp, ComputerState state, string app, string title)
    {
        lock (_gate)
        {
            // Temuan 2: Abaikan SEMUA event Agent saat session LOCKED
            // Hanya jalur unlock (OnScreenUnlocked) yang boleh mengakhiri LOCKED.
            // Agent mungkin melaporkan lock screen, idle, atau active app saat layar terkunci.
            if (_currentState == ComputerState.Locked)
            {
                _logger.LogDebug(
                    "StateMachine: abaikan Agent event {State} saat session LOCKED (app={App}), timestamp={Ts:O}",
                    state, app, timestamp);
                return ApplyAgentResult.IgnoredLocked;
            }

            // Abaikan SEMUA event Agent saat SLEEP_HIBERNATE
            // Hanya jalur wake (OnSystemWake) yang boleh mengakhiri SLEEP_HIBERNATE
            if (_currentState == ComputerState.SleepHibernate)
            {
                _logger.LogDebug(
                    "StateMachine: abaikan Agent event {State} saat session SLEEP_HIBERNATE (app={App}), timestamp={Ts:O}",
                    state, app, timestamp);
                return ApplyAgentResult.IgnoredSleepHibernate;
            }

            // Abaikan event Agent saat SHUTDOWN (kecuali recovery setelah shutdown batal)
            if (_currentState == ComputerState.Shutdown)
            {
                // Shutdown cancellation recovery: jika aktivitas nyata (ActiveApp)
                // muncul setelah grace period ≥5 detik dari _stateStart,
                // reset _shutdownWritten dan terima event seperti biasa.
                var gracePeriod = timestamp - _stateStart;
                if (state == ComputerState.ActiveApp && gracePeriod.TotalSeconds >= 5)
                {
                    _logger.LogWarning(
                        "StateMachine: Shutdown tampak dibatalkan; aktivitas ActiveApp pada {Ts:O} setelah grace period {GracePeriod:F1} detik. Memulihkan timeline.",
                        timestamp, gracePeriod.TotalSeconds);
                    _shutdownWritten = false;
                    // Recovery: langsung set state baru, TIDAK memanggil CloseCurrent
                    // (shutdown marker sudah tertulis, jangan tulis interval Shutdown duplikat)
                    _currentState = state;
                    _stateStart = timestamp;
                    _currentApp = app;
                    _currentTitle = title;
                    return ApplyAgentResult.AppliedResult;
                }
                else
                {
                    _logger.LogDebug(
                        "StateMachine: abaikan Agent event {State} saat session SHUTDOWN (app={App}), timestamp={Ts:O}",
                        state, app, timestamp);
                    return ApplyAgentResult.IgnoredShutdown;
                }
            }

            // Temuan 5: Jika timestamp event lebih awal dari state start,
            // gunakan waktu event sebagai timestamp (bukan TTL waktu WTSLogonTime yang mungkin basi).
            // Namun, jangan biarkan state mundur - abaikan event jika waktunya secara fatal konsisten.
            // PENGECEKAN: transisi pertama setelah Service start (BootLoginScreen) boleh menerima
            // timestamp basi (mis. idle lama dari Temuan 7). Kita clamp ke waktu terima event.
            if (timestamp < _stateStart)
            {
                var delta = (timestamp - _stateStart).Duration();

                // Khusus untuk transisi pertama setelah Service start (state BootLoginScreen):
                // Terima event tapi gunakan waktu terima (_clock.Now) sebagai timestamp transisi.
                // Instance Service yang baru tidak tahu histori sebelum start; interval boot
                // berakhir di waktu terima event, state baru mulai di waktu terima event.
                if (_currentState == ComputerState.BootLoginScreen)
                {
                    // Gunakan _clock.Now + 1 tick untuk memastikan end > _stateStart,
                    // agar CloseCurrent menulis transisi boot (walau durasi ~0).
                    var clampedTimestamp = _clock.Now.AddTicks(1);
                    _logger.LogInformation(
                        "StateMachine: timestamp Agent {Ts:O} lebih awal dari state start {Start:O} (delta={Delta}) pada transisi pertama (BootLoginScreen). Dijepit ke waktu terima {ClampedTs:O}.",
                        timestamp, _stateStart, delta, clampedTimestamp);

                    CloseCurrent(clampedTimestamp, state, app, title);
                    _currentState = state;
                    _stateStart = clampedTimestamp;
                    _currentApp = app;
                    _currentTitle = title;

                    _logger.LogDebug(
                        "StateMachine: Agent event {State} app={App} title={Title} pada {Ts:O} (dijepit dari {OriginalTs:O})",
                        state, app, title, clampedTimestamp, timestamp);
                    return ApplyAgentResult.AppliedResult;
                }

                // Untuk state lain (bukan BootLoginScreen): tolak event basi seperti biasa
                _logger.LogWarning(
                    "StateMachine: timestamp Agent {Ts:O} lebih awal dari state start {Start:O} (delta={Delta}). state={State}, app={App}. Event diabaikan - waktu tidak konsisten.",
                    timestamp, _stateStart, delta, _currentState, _currentApp);
                // Jangan perbarui _stateStart - hindari timeline yang rusak
                return ApplyAgentResult.IgnoredStaleTimestamp;
            }

            CloseCurrent(timestamp, state, app, title);
            _currentState = state;
            _stateStart = timestamp;
            _currentApp = app;
            _currentTitle = title;

            _logger.LogDebug(
                "StateMachine: Agent event {State} app={App} title={Title} pada {Ts:O}",
                state, app, title, timestamp);
            return ApplyAgentResult.AppliedResult;
        }
    }

    /// <summary>
    /// Implementasi IStateTransitionHandler: dipanggil oleh pipe handler saat
    /// Agen mengirim event transisi state.
    /// </summary>
    public Task<ApplyAgentResult> HandleAsync(StateTransitionEvent transitionEvent, CancellationToken cancellationToken = default)
    {
        var result = ApplyAgentEvent(transitionEvent.Timestamp, transitionEvent.State, transitionEvent.App, transitionEvent.Title);
        return Task.FromResult(result);
    }

    /// <summary>
    /// Tangani kunci layar: tutup blok terakhir, mulai LOCKED.
    /// Hanya update state kalau timestamp valid (>= _stateStart).
    /// Jika sedang SleepHibernate, tandai lockedDuringSleep dan JANGAN menutup interval tidur.
    /// </summary>
    public void OnScreenLocked(DateTimeOffset lockTime)
    {
        lock (_gate)
        {
            if (_currentState == ComputerState.Locked) return;
            if (_currentState == ComputerState.Shutdown) return;

            // Cek timestamp sebelum memanggil CloseCurrent
            if (lockTime < _stateStart)
            {
                var delta = (lockTime - _stateStart).Duration();
                _logger.LogWarning(
                    "StateMachine: timestamp lock {Ts:O} lebih awal dari state start {Start:O} (delta={Delta}). Event diabaikan - tidak mundurkan _stateStart.",
                    lockTime, _stateStart, delta);
                return;
            }

            // Jika sedang tidur (SleepHibernate): tandai bahwa lock terjadi selama tidur
            // JANGAN menutup interval tidur, JANGAN menimpa _stateBeforeLock
            if (_currentState == ComputerState.SleepHibernate)
            {
                _lockedDuringSleep = true;
                _logger.LogInformation("StateMachine: lock saat SLEEP_HIBERNATE — ditandai, interval tidur tidak ditutup");
                return;
            }

            _stateBeforeLock = _currentState;
            CloseCurrent(lockTime, ComputerState.Locked, "SYSTEM", "Lock Screen");
            // Hanya update state jika CloseCurrent berhasil (tidak return di tengah)
            // CloseCurrent return jika end <= _stateStart, tapi kita sudah cek di atas
            _currentState = ComputerState.Locked;
            _stateStart = lockTime;
            _currentApp = "SYSTEM";
            _currentTitle = "Lock Screen";
            _logger.LogInformation("StateMachine: layar terkunci pada {Time:O}", lockTime);
        }
    }

    /// <summary>
    /// Tangani buka kunci: tutup LOCKED, kembalikan ke state sebelumnya.
    /// Hanya update state kalau timestamp valid (>= _stateStart).
    /// Jika state LOCKED tapi _stateBeforeLock == SleepHibernate (lockedDuringSleep path),
    /// gunakan _stateBeforeSleep sebagai previous.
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

            if (_currentState == ComputerState.Shutdown) return;

            // Cek timestamp sebelum memanggil CloseCurrent
            if (unlockTime < _stateStart)
            {
                var delta = (unlockTime - _stateStart).Duration();
                _logger.LogWarning(
                    "StateMachine: timestamp unlock {Ts:O} lebih awal dari state start {Start:O} (delta={Delta}). Event diabaikan - tidak mundurkan _stateStart.",
                    unlockTime, _stateStart, delta);
                return;
            }

            // Defensif: jika _stateBeforeLock == SleepHibernate (dari lockedDuringSleep path),
            // gunakan _stateBeforeSleep sebagai previous state
            ComputerState previous;
            var beforeLock = _stateBeforeLock;
            if (beforeLock == ComputerState.SleepHibernate)
            {
                previous = _stateBeforeSleep ?? ComputerState.ActiveApp;
                _logger.LogWarning("StateMachine: unlock dengan _stateBeforeLock=SleepHibernate — menggunakan _stateBeforeSleep={Previous} sebagai previous", previous);
            }
            else
            {
                previous = beforeLock ?? ComputerState.ActiveApp;
            }

            CloseCurrent(unlockTime, previous, "SYSTEM", "User Unlock");
            _currentState = previous;
            _stateStart = unlockTime;
            _currentApp = "SYSTEM";
            _currentTitle = "User Unlock";
            _stateBeforeLock = null;
            _stateBeforeSleep = null; // episode tidur selesai; jangan biarkan nilai basi
            _lockedDuringSleep = false; // pastikan reset
            _logger.LogInformation("StateMachine: layar dibuka pada {Time:O}, state → {State}", unlockTime, previous);
        }
    }

    /// <summary>
    /// Tangani tidur: tutup blok terakhir, mulai SLEEP_HIBERNATE.
    /// Hanya update state kalau timestamp valid (>= _stateStart).
    /// </summary>
    public void OnSystemSleep(DateTimeOffset sleepTime)
    {
        lock (_gate)
        {
            if (_currentState == ComputerState.SleepHibernate) return;
            if (_currentState == ComputerState.Shutdown) return;

            if (sleepTime < _stateStart)
            {
                var delta = (sleepTime - _stateStart).Duration();
                _logger.LogWarning(
                    "StateMachine: timestamp sleep {Ts:O} lebih awal dari state start {Start:O} (delta={Delta}). Event diabaikan - tidak mundurkan _stateStart.",
                    sleepTime, _stateStart, delta);
                return;
            }

            _lockedDuringSleep = false;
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
    /// Hanya update state kalau timestamp valid (>= _stateStart).
    /// Jika lockedDuringSleep=true: tutup SleepHibernate dengan next=Locked, pulihkan state sebelum tidur ke _stateBeforeLock.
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

            if (wakeTime < _stateStart)
            {
                var delta = (wakeTime - _stateStart).Duration();
                _logger.LogWarning(
                    "StateMachine: timestamp wake {Ts:O} lebih awal dari state start {Start:O} (delta={Delta}). Event diabaikan - tidak mundurkan _stateStart.",
                    wakeTime, _stateStart, delta);
                return;
            }

            var beforeSleep = _stateBeforeSleep ?? ComputerState.ActiveApp;

            if (_lockedDuringSleep)
            {
                // Lock terjadi saat tidur: tutup SleepHibernate dengan next=Locked
                // Pulihkan state sebelum tidur ke _stateBeforeLock agar unlock bisa memulihkannya.
                // PENGECUALIAN: kalau mesin SUDAH terkunci sebelum tidur (beforeSleep == Locked),
                // _stateBeforeLock sudah berisi state sebelum lock pertama — JANGAN timpa dengan
                // Locked, kalau tidak unlock nanti memulihkan ke Locked dan mesin macet di LOCKED.
                _lockedDuringSleep = false;
                CloseCurrent(wakeTime, ComputerState.Locked, "SYSTEM", "Lock Screen");
                if (beforeSleep != ComputerState.Locked)
                {
                    _stateBeforeLock = beforeSleep;
                }
                _currentState = ComputerState.Locked;
                _stateStart = wakeTime;
                _currentApp = "SYSTEM";
                _currentTitle = "Lock Screen";
                _stateBeforeSleep = null;
                _logger.LogInformation("StateMachine: sistem bangun (lockedDuringSleep) pada {Time:O}, state → LOCKED (beforeSleep={BeforeSleep})", wakeTime, beforeSleep);
            }
            else
            {
                // Normal wake: tutup SleepHibernate, pulihkan state sebelum tidur
                CloseCurrent(wakeTime, beforeSleep, "SYSTEM", "System Wake");
                _currentState = beforeSleep;
                _stateStart = wakeTime;
                _currentApp = "SYSTEM";
                _currentTitle = "System Wake";
                _stateBeforeSleep = null;
                _logger.LogInformation("StateMachine: sistem bangun pada {Time:O}, state → {State}", wakeTime, beforeSleep);
            }
        }
    }

    /// <summary>
    /// Tangani shutdown: tutup blok terakhir, tulis SHUTDOWN, tandai selesai.
    /// Penulisan interval terakhir + marker shutdown dilakukan secara ATOMIK (satu operasi file)
    /// untuk mencegah hanya interval terakhir tertulis tanpa marker shutdown.
    /// </summary>
    public async Task OnSystemShutdownAsync(DateTimeOffset shutdownTime, CancellationToken cancellationToken = default)
    {
        // Dapatkan info shutdown & siapkan transisi di dalam lock
        StateTransition? lastTransition = null;
        ComputerState finalState = ComputerState.BootLoginScreen;
        string finalApp = "SYSTEM";
        string finalTitle = "";
        List<StateTransition> transitions;

        lock (_gate)
        {
            if (_shutdownWritten) return;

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

            // Episode tidur (kalau ada) berakhir di shutdown — jangan biarkan _stateBeforeSleep basi
            _stateBeforeSleep = null;

            // Bangun marker shutdown
            var shutdownTransition = StateTransition.Create(
                shutdownTime, shutdownTime, ComputerState.Shutdown, "SYSTEM", "System Shutdown");

            // Siapkan list transisi untuk penulisan atomik
            transitions = new List<StateTransition>();
            if (lastTransition != null) transitions.Add(lastTransition);
            transitions.Add(shutdownTransition);
        }

        // Tulis SEMUA transisi (interval terakhir + marker shutdown) secara ATOMIK
        // Gunakan CancellationToken.None agar penulisan tidak dibatalkan oleh host shutdown
        // (penulisan ini kritis dan harus selesai)
        try
        {
            await _writer.WriteTransitionsAsync(transitions, CancellationToken.None).ConfigureAwait(false);
            
            lock (_gate)
            {
                // Hanya tandai _shutdownWritten = true SETELAH penulisan berhasil
                _shutdownWritten = true;
            }

            _logger.LogInformation("StateMachine: SHUTDOWN ditulis secara atomik pada {Time:O} (interval terakhir + marker)", shutdownTime);
        }
        catch (Exception ex)
        {
            // Jika penulisan gagal, JANGAN set _shutdownWritten agar bisa dicoba lagi
            _logger.LogError(ex, "StateMachine: GAGAL menulis SHUTDOWN atomik pada {Time:O}: {Error}", shutdownTime, ex.Message);
            throw;
        }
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

    /// <summary>
    /// Hanya untuk unit test: mengembalikan state saat ini.
    /// </summary>
    internal ComputerState GetCurrentStateForTest()
    {
        lock (_gate) return _currentState;
    }

    /// <summary>
    /// Hanya untuk unit test: mengembalikan _stateStart saat ini.
    /// </summary>
    internal DateTimeOffset GetStateStartForTest()
    {
        lock (_gate) return _stateStart;
    }

    /// <summary>
    /// Hanya untuk unit test / fallback: mengembalikan waktu terakhir state ditulis.
    /// Digunakan oleh ShutdownEventLogFallback untuk menentukan batas waktu pencarian Event Log.
    /// </summary>
    internal DateTimeOffset GetLastWriteTimeForTest()
    {
        lock (_gate) return _stateStart;
    }
}