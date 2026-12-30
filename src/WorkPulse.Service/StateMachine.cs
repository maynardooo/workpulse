using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using WorkPulse.Core.Collection;
using WorkPulse.Core.Domain;
using WorkPulse.Core.Privacy;
using WorkPulse.Core.Storage;
using WorkPulse.Service.LiveState;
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
    private readonly ExclusionFilter _exclusionFilter;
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
    private bool _openIntervalClosed;

    /// <summary>
    /// Mode excluded (Fase 5.1, keputusan 0.3): aplikasi foreground saat ini
    /// dikecualikan — tidak ada interval yang terbuka, snapshot live
    /// mengembalikan app/title kosong. Interval sebelumnya sudah ditutup saat
    /// masuk mode ini; interval baru dibuka TANPA CloseCurrent saat aplikasi
    /// non-excluded muncul.
    /// </summary>
    private bool _currentExcluded;

    /// <param name="exclusionFilter">Filter pengecualian (Fase 5.1). Opsional:
    /// 6 call site <c>new StateMachine(</c> di tes tidak menyediakannya —
    /// null berarti filter baru berisi DefaultRules. Produksi selalu
    /// menyuntikkan singleton yang sama dengan LiveStateReporter
    /// (Program.cs), supaya daftar dari server berlaku di sini.</param>
    public StateMachine(
        IJsonLStateWriter writer,
        IClock clock,
        ILogger<StateMachine> logger,
        ExclusionFilter? exclusionFilter = null)
    {
        _writer = writer ?? throw new ArgumentNullException(nameof(writer));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _exclusionFilter = exclusionFilter ?? new ExclusionFilter();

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

                    // Fase 5.1: aktivitas pertama setelah pembatalan bisa
                    // saja dikecualikan — masuk mode excluded (tanpa judul di log).
                    if (_exclusionFilter.IsExcluded(app, title))
                    {
                        _currentExcluded = true;
                        _currentState = state;
                        _stateStart = timestamp;
                        _currentApp = "";
                        _currentTitle = "";
                        _logger.LogInformation(
                            "StateMachine: aktivitas setelah shutdown batal dikecualikan pada {Ts:O} — masuk mode excluded.",
                            timestamp);
                        return ApplyAgentResult.IgnoredExcluded;
                    }

                    // Recovery: langsung set state baru, TIDAK memanggil CloseCurrent
                    // (shutdown marker sudah tertulis, jangan tulis interval Shutdown duplikat)
                    _currentExcluded = false;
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

            // Fase 5.1 (keputusan 0.3): aplikasi yang dikecualikan tidak dicatat.
            // Cek di sini — sesudah guard Locked/Sleep/Shutdown, sebelum
            // penanganan timestamp basi — supaya event excluded tidak pernah
            // masuk jalur clamp/penolakan timestamp dan tidak pernah membuka
            // interval. Log transisi ini TIDAK memuat judul.
            if (_exclusionFilter.IsExcluded(app, title))
            {
                if (_currentExcluded)
                {
                    // Sudah excluded: perbarui state/start saja, tetap excluded.
                    // Timestamp tidak boleh mundur.
                    _currentState = state;
                    if (timestamp > _stateStart)
                    {
                        _stateStart = timestamp;
                    }

                    _logger.LogDebug(
                        "StateMachine: tetap dalam mode excluded (state={State}) pada {Ts:O}",
                        state, timestamp);
                    return ApplyAgentResult.IgnoredExcluded;
                }

                // Belum excluded: tutup interval sebelumnya (bila ada) lalu
                // masuk mode excluded — tanpa membuka interval baru.
                CloseCurrent(timestamp, state, app, title);
                _currentExcluded = true;
                _currentState = state;
                _stateStart = timestamp > _stateStart ? timestamp : _stateStart;
                _currentApp = "";
                _currentTitle = "";
                _logger.LogInformation(
                    "StateMachine: aplikasi dikecualikan pada {Ts:O}; interval sebelumnya ditutup, tidak ada interval baru.",
                    timestamp);
                return ApplyAgentResult.IgnoredExcluded;
            }

            // Sedang excluded dan aplikasi TIDAK dikecualikan: buka interval
            // baru TANPA CloseCurrent (tidak ada interval excluded yang perlu
            // ditutup). Timestamp tidak boleh mundur.
            if (_currentExcluded)
            {
                _currentExcluded = false;
                _currentState = state;
                _stateStart = timestamp > _stateStart ? timestamp : _stateStart;
                _currentApp = app;
                _currentTitle = title;
                _logger.LogInformation(
                    "StateMachine: keluar dari mode excluded pada {Ts:O}; interval baru dibuka.",
                    timestamp);
                return ApplyAgentResult.AppliedResult;
            }

            // Temuan 5: Jika timestamp event lebih awal dari state start,
            // gunakan waktu event sebagai timestamp (bukan TTL waktu WTSLogonTime yang mungkin basi).
            // Namun, jangan biarkan state mundur - abaikan event jika waktunya tidak konsisten.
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
                        "StateMachine: Agent event {State} app={App} pada {Ts:O} (dijepit dari {OriginalTs:O})",
                        state, app, clampedTimestamp, timestamp);
                    return ApplyAgentResult.AppliedResult;
                }

                // Khusus untuk event DesktopIdle: timestamp-nya adalah waktu input
                // terakhir, yang bisa lebih awal dari _stateStart bila judul/aplikasi
                // berubah setelah input terakhir (mis. autoplay ganti episode atau
                // badge notifikasi berubah). Waktu input terakhir tidak berubah
                // selama tidak ada input, jadi penolakan akan berulang selamanya
                // dan sesi pasif tercatat Aktif. Jepit ke _stateStart lalu lanjutkan
                // seperti biasa: CloseCurrent(_stateStart, ...) adalah no-op
                // (guard end <= _stateStart), jadi interval aktif berakhir tepat
                // di _stateStart dan idle mulai di sana. Aman: event DesktopIdle
                // yang basi berarti tidak ada input setelah _stateStart (kalau ada,
                // Agent akan melapor ActiveApp, bukan idle).
                if (state == ComputerState.DesktopIdle)
                {
                    var clampedTimestamp = _stateStart;
                    _logger.LogInformation(
                        "StateMachine: timestamp Agent {Ts:O} lebih awal dari state start {Start:O} (delta={Delta}) pada event DesktopIdle. Dijepit ke state start {ClampedTs:O}.",
                        timestamp, _stateStart, delta, clampedTimestamp);

                    CloseCurrent(clampedTimestamp, state, app, title);
                    _currentState = state;
                    _stateStart = clampedTimestamp;
                    _currentApp = app;
                    _currentTitle = title;

                    _logger.LogDebug(
                        "StateMachine: Agent event {State} app={App} pada {Ts:O} (dijepit dari {OriginalTs:O})",
                        state, app, clampedTimestamp, timestamp);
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
                "StateMachine: Agent event {State} app={App} pada {Ts:O}",
                state, app, timestamp);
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
    /// Pecah interval yang sedang terbuka bila sudah berjalan >= <paramref name="maxOpenDuration"/>:
    /// tulis baris JSONL untuk [_stateStart, sekarang), lalu buka lagi interval yang sama
    /// (state/app/title tidak berubah) mulai sekarang. Dipanggil berkala dari
    /// <see cref="WorkPulseWorker"/> (tiap siklus reconcile).
    ///
    /// Tanpa ini, sesi panjang tanpa pergantian state tidak menghasilkan satu baris pun
    /// sampai state berubah: Agent hanya mengirim transisi saat state/app/title berubah,
    /// dan baris JSONL hanya ditulis saat interval menutup. Insiden Dell 2026-12-25:
    /// interval DesktopIdle chrome.exe (nonton YouTube pasif) terbuka sejak 01:02:48
    /// tanpa satu baris pun berjam-jam — dashboard kosong, uploader tidak mengirim
    /// apa-apa (last_seen beku). Setelah dipecah, _stateStart = sekarang, jadi
    /// interval yang sama tidak ditulis dua kali.
    /// Mengembalikan true bila ada interval yang dipecah.
    /// </summary>
    public bool SplitOpenIntervalIfStale(TimeSpan maxOpenDuration)
    {
        lock (_gate)
        {
            if (_disposed || _shutdownWritten) return false;
            // Fase 5.1: saat excluded tidak ada interval yang terbuka — tidak
            // ada yang dipecah.
            if (_currentExcluded) return false;
            if (maxOpenDuration <= TimeSpan.Zero) return false;

            var now = _clock.Now;
            var openFor = now - _stateStart;
            if (openFor < maxOpenDuration) return false;

            CloseCurrent(now, _currentState, _currentApp, _currentTitle);
            _stateStart = now;

            _logger.LogInformation(
                "StateMachine: interval {State} app={App} terbuka {OpenMinutes:F1} menit — dipecah (tulis + buka lagi pada {Now:O}).",
                _currentState, _currentApp, openFor.TotalMinutes, now);
            return true;
        }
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
                    "StateMachine: timestamp lock {Ts:O} lebih awal dari state start {Start:O} (delta={Delta}). Event diabaikan - _stateStart tidak dimundurkan.",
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
                    "StateMachine: timestamp unlock {Ts:O} lebih awal dari state start {Start:O} (delta={Delta}). Event diabaikan - _stateStart tidak dimundurkan.",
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
                    "StateMachine: timestamp sleep {Ts:O} lebih awal dari state start {Start:O} (delta={Delta}). Event diabaikan - _stateStart tidak dimundurkan.",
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
                    "StateMachine: timestamp wake {Ts:O} lebih awal dari state start {Start:O} (delta={Delta}). Event diabaikan - _stateStart tidak dimundurkan.",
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
            // Fase 5.1: bila sedang excluded, tidak ada interval yang terbuka —
            // lewati penulisan interval terakhir, hanya marker shutdown yang ditulis.
            if (!_currentExcluded && shutdownTime > _stateStart)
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
                // (atau sedang excluded: tidak ada interval yang boleh ditulis).
                _currentExcluded = false;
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
    /// Tutup interval yang sedang terbuka saat Service berhenti (WP-SRVC-001).
    ///
    /// Berbeda dari <see cref="OnSystemShutdownAsync"/>, metode ini TIDAK
    /// menulis marker SHUTDOWN: berhenti Service (mis. restart admin) bukan
    /// shutdown OS, jadi menulis marker akan memalsukan peristiwa shutdown
    /// di timeline. Marker shutdown tetap eksklusif milik jalur OS shutdown
    /// (<see cref="WorkPulseWorker.HandleSystemShutdownAsync"/>).
    ///
    /// Idempotent: panggilan kedua — mis. <see cref="Dispose"/> setelah
    /// finally worker — tidak menulis dua kali. No-op bila jalur shutdown
    /// OS sudah menulis interval + marker (<c>_shutdownWritten</c>).
    /// Bila penulisan gagal, exception dilempar agar pemanggil bisa retry
    /// (finally worker → <c>StopAsync</c> → <see cref="Dispose"/>); flag
    /// <c>_openIntervalClosed</c> hanya di-set setelah tulis berhasil.
    /// </summary>
    public void CloseOpenInterval(DateTimeOffset end)
    {
        lock (_gate)
        {
            if (_disposed || _shutdownWritten || _openIntervalClosed || _currentState == ComputerState.Shutdown)
            {
                return;
            }

            if (end <= _stateStart)
            {
                // Tidak ada interval yang perlu ditulis; tandai tertutup agar
                // panggilan berikut tidak mencoba lagi.
                _openIntervalClosed = true;
                return;
            }

            var start = _stateStart;
            try
            {
                CloseCurrent(end, _currentState, _currentApp, _currentTitle);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "StateMachine: GAGAL menutup interval terbuka saat stop (WP-SRVC-001) state={State} app={App} start={Start:O} end={End:O}",
                    _currentState, _currentApp, start, end);
                throw;
            }

            _stateStart = end;
            _openIntervalClosed = true;
            _logger.LogInformation(
                "StateMachine: interval terbuka {State} app={App} ditutup saat stop (WP-SRVC-001) {Start:O} → {End:O}",
                _currentState, _currentApp, start, end);
        }
    }

    /// <summary>
    /// Tutup blok state saat ini dan tulis baris JSONL.
    /// Fase 5.1: bila periode yang ditutup adalah periode excluded, lewati
    /// penulisan JSONL dan matikan flag excluded (periode berakhir).
    /// </summary>
    private void CloseCurrent(DateTimeOffset end, ComputerState nextState, string nextApp, string nextTitle)
    {
        if (_currentExcluded)
        {
            _currentExcluded = false;
            return;
        }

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
                    "StateMachine: mengabaikan periode nol (end <= start), tidak menulis transisi.");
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
        // WP-SRVC-001: jaring pengaman terakhir — tutup interval terbuka
        // sebelum mesin dibuang. Best-effort: kegagalan tulis tidak boleh
        // melempar dari Dispose (jalur finally worker + StopAsync sudah
        // mencoba lebih dulu dan me-log kegagalannya).
        try
        {
            CloseOpenInterval(_clock.Now);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "StateMachine: GAGAL menutup interval terbuka saat Dispose (WP-SRVC-001); interval terakhir mungkin hilang.");
        }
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
    /// Snapshot interval yang sedang terbuka (state/app/title/since) untuk
    /// reporter live-state. Hanya membaca; tidak menulis JSONL.
    /// Fase 5.1: bila sedang excluded, app/title kosong (tidak ada interval
    /// yang terbuka).
    /// </summary>
    public LiveStateSnapshot GetCurrentSnapshot()
    {
        lock (_gate)
        {
            if (_currentExcluded)
            {
                return new LiveStateSnapshot(_currentState, "", "", _stateStart);
            }

            return new LiveStateSnapshot(_currentState, _currentApp, _currentTitle, _stateStart);
        }
    }
}