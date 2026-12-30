using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging;
using WorkPulse.Core.Collection;
using WorkPulse.Core.Domain;
using WorkPulse.Core.Storage;
using Xunit;

namespace WorkPulse.Service.Tests;

public sealed class FakeClock : IClock
{
    public DateTimeOffset Now { get; set; }
    public FakeClock(DateTimeOffset now) => Now = now;
}

public sealed class StateMachineTests
{
    [Fact]
    public void BootLoginScreen_ToLogon_ToActiveApp_TimelineIsContinuous()
    {
        var writer = new MockJsonLStateWriter();
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 21, 7, 58, 0, TimeSpan.FromHours(7)));
        var machine = new WorkPulse.Service.StateMachine(writer, clock, new TestLogger());

        machine.StartBootLoginScreen();

        var logonTime = new DateTimeOffset(2026, 12, 21, 7, 59, 0, TimeSpan.FromHours(7));
        machine.OnUserLogon(logonTime);

        var appChange = new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.FromHours(7));
        machine.ApplyAgentEvent(appChange, ComputerState.ActiveApp, "chrome.exe", "Google Chrome");

        var transitions = writer.Transitions;
        Assert.Equal(2, transitions.Count);

        // BootLoginScreen: 7:58 → 7:59
        var t1 = transitions.ElementAt(0);
        Assert.Equal(ComputerState.BootLoginScreen, t1.State);
        Assert.Equal(new DateTimeOffset(2026, 12, 21, 7, 58, 0, TimeSpan.FromHours(7)), t1.Start);
        Assert.Equal(logonTime, t1.End);
        Assert.Equal(60, t1.Dur);

        // ActiveApp: 7:59 → 8:00
        var t2 = transitions.ElementAt(1);
        Assert.Equal(ComputerState.ActiveApp, t2.State);
        Assert.Equal(logonTime, t2.Start);
        Assert.Equal(appChange, t2.End);
        Assert.Equal(60, t2.Dur);

        // Continuity: end of t1 = start of t2
        Assert.Equal(t1.End, t2.Start);
    }

    [Fact]
    public void ActiveApp_ToLocked_ToActiveApp_TimelineIsContinuous()
    {
        var writer = new MockJsonLStateWriter();
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.FromHours(7)));
        var machine = new WorkPulse.Service.StateMachine(writer, clock, new TestLogger());

        machine.StartBootLoginScreen();
        machine.OnUserLogon(clock.Now);
        machine.ApplyAgentEvent(clock.Now.AddMinutes(1), ComputerState.ActiveApp, "chrome.exe", "Google Chrome");

        var lockTime = clock.Now.AddMinutes(5);
        machine.OnScreenLocked(lockTime);

        var unlockTime = clock.Now.AddMinutes(10);
        machine.OnScreenUnlocked(unlockTime);

        var transitions = writer.Transitions;
        Assert.Equal(3, transitions.Count);

        // ActiveApp: 8:01 → 8:05
        var tActiveBeforeLock = transitions[1];
        Assert.Equal(ComputerState.ActiveApp, tActiveBeforeLock.State);
        Assert.Equal(clock.Now.AddMinutes(1), tActiveBeforeLock.Start);
        Assert.Equal(lockTime, tActiveBeforeLock.End);

        // Locked: 8:05 → 8:10
        var tLocked = transitions[2];
        Assert.Equal(ComputerState.Locked, tLocked.State);
        Assert.Equal(lockTime, tLocked.Start);
        Assert.Equal(unlockTime, tLocked.End);

        // Continuity check
        for (int i = 1; i < transitions.Count; i++)
        {
            Assert.Equal(transitions[i - 1].End, transitions[i].Start);
        }
    }

    [Fact]
    public void ActiveApp_ToSleep_ToWake_TimelineIsContinuous()
    {
        var writer = new MockJsonLStateWriter();
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.FromHours(7)));
        var machine = new WorkPulse.Service.StateMachine(writer, clock, new TestLogger());

        machine.StartBootLoginScreen();
        machine.OnUserLogon(clock.Now);
        machine.ApplyAgentEvent(clock.Now.AddMinutes(1), ComputerState.ActiveApp, "chrome.exe", "Google Chrome");

        var sleepTime = clock.Now.AddMinutes(5);
        machine.OnSystemSleep(sleepTime);

        var wakeTime = clock.Now.AddMinutes(10);
        machine.OnSystemWake(wakeTime);

        var transitions = writer.Transitions;
        Assert.Equal(3, transitions.Count);

        // SleepHibernate: 8:05 → 8:10
        var tSleep = transitions[2];
        Assert.Equal(ComputerState.SleepHibernate, tSleep.State);
        Assert.Equal(sleepTime, tSleep.Start);
        Assert.Equal(wakeTime, tSleep.End);

        // Continuity
        for (int i = 1; i < transitions.Count; i++)
        {
            Assert.Equal(transitions[i - 1].End, transitions[i].Start);
        }
    }

    [Fact]
    public async Task Shutdown_WritesShutdownTransition()
    {
        var writer = new MockJsonLStateWriter();
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 21, 17, 0, 0, TimeSpan.FromHours(7)));
        var machine = new WorkPulse.Service.StateMachine(writer, clock, new TestLogger());

        machine.StartBootLoginScreen();
        machine.OnUserLogon(clock.Now);

        var shutdownTime = clock.Now.AddHours(9);
        await machine.OnSystemShutdownAsync(shutdownTime);

        var last = writer.Transitions[^1];
        Assert.Equal(ComputerState.Shutdown, last.State);
        Assert.Equal("SYSTEM", last.App);
        Assert.Equal("System Shutdown", last.Title);
        Assert.Equal(0, last.Dur);
    }

    [Fact]
    public async Task Shutdown_WritesLastIntervalBeforeMarker()
    {
        // Arrange: State with active session that has an open interval
        var writer = new MockJsonLStateWriter();
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 21, 8, 30, 0, TimeSpan.FromHours(7)));
        var machine = new WorkPulse.Service.StateMachine(writer, clock, new TestLogger());

        machine.StartBootLoginScreen();
        machine.OnUserLogon(clock.Now);
        machine.ApplyAgentEvent(clock.Now.AddMinutes(5), ComputerState.ActiveApp, "chrome.exe", "Chrome");

        // Act: Shutdown
        var shutdownTime = clock.Now.AddMinutes(10);
        await machine.OnSystemShutdownAsync(shutdownTime);

        // Assert: 3 transisi ditulis
        // 1. ActiveApp: 08:30 → 08:35 (dari ApplyAgentEvent) dengan app="SYSTEM", title=""
        //    (karena OnUserLogon mengatur app="SYSTEM" sebelum ApplyAgentEvent)
        // 2. ActiveApp: 08:35 → 08:40 (interval terakhir sebelum shutdown)
        // 3. SHUTDOWN marker (durasi 0)
        var transitions = writer.Transitions.ToList();
        Assert.Equal(3, transitions.Count);

        // Verifikasi transisi ke-1 - gunakan app/title dari state sebelum ApplyAgentEvent
        var firstInterval = transitions[0];
        Assert.Equal(ComputerState.ActiveApp, firstInterval.State);
        Assert.Equal("SYSTEM", firstInterval.App); // OnUserLogon mengatur SYSTEM
        Assert.Equal("User Logon", firstInterval.Title); // OnUserLogon sets "User Logon"
        Assert.Equal(clock.Now, firstInterval.Start);
        Assert.Equal(clock.Now.AddMinutes(5), firstInterval.End);

        // Verifikasi transisi ke-2 adalah interval terakhir sebelum shutdown
        var lastInterval = transitions[1];
        Assert.Equal(ComputerState.ActiveApp, lastInterval.State);
        Assert.Equal("chrome.exe", lastInterval.App);
        Assert.Equal("Chrome", lastInterval.Title);
        Assert.Equal(clock.Now.AddMinutes(5), lastInterval.Start);
        Assert.Equal(shutdownTime, lastInterval.End);

        // Verifikasi transisi ke-3 adalah shutdown marker
        var shutdownMarker = transitions[2];
        Assert.Equal(ComputerState.Shutdown, shutdownMarker.State);
        Assert.Equal("SYSTEM", shutdownMarker.App);
        Assert.Equal("System Shutdown", shutdownMarker.Title);
        Assert.Equal(0, shutdownMarker.Dur);
    }

    /// <summary>
    /// Regresi insiden Dell 2026-12-25: interval DesktopIdle chrome.exe (nonton
    /// YouTube pasif) terbuka sejak 01:02:48 tanpa satu baris pun — dashboard kosong,
    /// uploader tidak mengirim apa-apa. Interval yang sudah berjalan >= ambang
    /// harus dipecah: ditulis lalu dibuka lagi dengan state yang sama.
    /// </summary>
    [Fact]
    public void OpenInterval_SplitAfterThreshold_WritesRowAndReopensSameState()
    {
        var writer = new MockJsonLStateWriter();
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 25, 1, 2, 48, TimeSpan.FromHours(7)));
        var machine = new WorkPulse.Service.StateMachine(writer, clock, new TestLogger());

        machine.StartBootLoginScreen();
        machine.OnUserLogon(clock.Now);
        machine.ApplyAgentEvent(clock.Now, ComputerState.DesktopIdle, "chrome.exe", "YouTube");

        // 14 menit kemudian: belum waktunya dipecah.
        clock.Now = clock.Now.AddMinutes(14);
        Assert.False(machine.SplitOpenIntervalIfStale(TimeSpan.FromMinutes(15)));
        Assert.DoesNotContain(writer.Transitions, t => t.App == "chrome.exe");

        // 16 menit sejak interval dibuka: pecah.
        clock.Now = clock.Now.AddMinutes(2);
        Assert.True(machine.SplitOpenIntervalIfStale(TimeSpan.FromMinutes(15)));

        var chromeRows = writer.Transitions.Where(t => t.App == "chrome.exe").ToList();
        Assert.Single(chromeRows);
        var split = chromeRows[0];
        Assert.Equal(ComputerState.DesktopIdle, split.State);
        Assert.Equal(new DateTimeOffset(2026, 12, 25, 1, 2, 48, TimeSpan.FromHours(7)), split.Start);
        Assert.Equal(new DateTimeOffset(2026, 12, 25, 1, 18, 48, TimeSpan.FromHours(7)), split.End);
        Assert.Equal(960, split.Dur);

        // Interval dibuka lagi dengan state yang sama mulai waktu pecah.
        Assert.Equal(ComputerState.DesktopIdle, machine.GetCurrentStateForTest());
        Assert.Equal(new DateTimeOffset(2026, 12, 25, 1, 18, 48, TimeSpan.FromHours(7)), machine.GetStateStartForTest());

        // Panggil lagi segera: tidak ada yang dipecah (interval baru belum cukup lama).
        Assert.False(machine.SplitOpenIntervalIfStale(TimeSpan.FromMinutes(15)));
        Assert.Single(writer.Transitions.Where(t => t.App == "chrome.exe"));
    }

    /// <summary>
    /// Kasus yang sama untuk LOCKED: interval kunci raksasa (insiden 24 Des:
    /// 14.203 detik) harus dipecah juga, bukan menunggu unlock.
    /// </summary>
    [Fact]
    public void OpenInterval_LockedSplit_WritesLockedRow()
    {
        var writer = new MockJsonLStateWriter();
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 24, 17, 14, 16, TimeSpan.FromHours(7)));
        var machine = new WorkPulse.Service.StateMachine(writer, clock, new TestLogger());

        machine.StartBootLoginScreen();
        machine.OnUserLogon(clock.Now);
        machine.ApplyAgentEvent(clock.Now.AddMinutes(1), ComputerState.ActiveApp, "chrome.exe", "YouTube");
        var lockTime = clock.Now.AddMinutes(2);
        machine.OnScreenLocked(lockTime);

        // Interval LOCKED terbuka 3 jam tanpa unlock: pecah.
        clock.Now = lockTime.AddHours(3);
        Assert.True(machine.SplitOpenIntervalIfStale(TimeSpan.FromMinutes(15)));

        var lockedRows = writer.Transitions.Where(t => t.State == ComputerState.Locked).ToList();
        Assert.Single(lockedRows);
        Assert.Equal(lockTime, lockedRows[0].Start);
        Assert.Equal(lockTime.AddHours(3), lockedRows[0].End);
        Assert.Equal(3 * 3600, lockedRows[0].Dur);

        // State tetap Locked, mulai lagi dari waktu pecah.
        Assert.Equal(ComputerState.Locked, machine.GetCurrentStateForTest());
        Assert.Equal(lockTime.AddHours(3), machine.GetStateStartForTest());
    }

    /// <summary>
    /// Setelah shutdown ditulis, tidak ada lagi yang dipecah.
    /// </summary>
    [Fact]
    public async Task OpenInterval_AfterShutdown_NoSplit()
    {
        var writer = new MockJsonLStateWriter();
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 21, 8, 30, 0, TimeSpan.FromHours(7)));
        var machine = new WorkPulse.Service.StateMachine(writer, clock, new TestLogger());

        machine.StartBootLoginScreen();
        machine.OnUserLogon(clock.Now);
        machine.ApplyAgentEvent(clock.Now.AddMinutes(5), ComputerState.ActiveApp, "chrome.exe", "Chrome");

        var shutdownTime = clock.Now.AddMinutes(10);
        await machine.OnSystemShutdownAsync(shutdownTime);
        var countAfterShutdown = writer.Transitions.Count;

        clock.Now = shutdownTime.AddHours(2);
        Assert.False(machine.SplitOpenIntervalIfStale(TimeSpan.FromMinutes(15)));
        Assert.Equal(countAfterShutdown, writer.Transitions.Count);
    }

    /// <summary>
    /// Ambang tidak positif (mis. salah konfigurasi) tidak pernah memecah.
    /// </summary>
    [Fact]
    public void OpenInterval_NonPositiveThreshold_NeverSplits()
    {
        var writer = new MockJsonLStateWriter();
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.FromHours(7)));
        var machine = new WorkPulse.Service.StateMachine(writer, clock, new TestLogger());

        machine.StartBootLoginScreen();
        machine.OnUserLogon(clock.Now);
        machine.ApplyAgentEvent(clock.Now.AddMinutes(1), ComputerState.ActiveApp, "chrome.exe", "Chrome");

        clock.Now = clock.Now.AddHours(1);
        Assert.False(machine.SplitOpenIntervalIfStale(TimeSpan.Zero));
        Assert.False(machine.SplitOpenIntervalIfStale(TimeSpan.FromMinutes(-5)));
        Assert.Single(writer.Transitions);
    }

    private sealed class TestLogger : ILogger<WorkPulse.Service.StateMachine>, IDisposable
    {
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null!;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) { }
        public void Dispose() { }
    }

    /// <summary>
    /// Test logger yang menangkap log messages untuk verifikasi.
    /// </summary>
    public sealed class CapturingTestLogger : ILogger<WorkPulse.Service.StateMachine>
    {
        public List<string> LogMessages { get; } = new();
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null!;
        public bool IsEnabled(LogLevel logLevel) => true;

#pragma warning disable xUnit1013 // Log implements ILogger.Log; it is not a test method and must stay public.
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            LogMessages.Add(formatter(state, exception));
        }
#pragma warning restore xUnit1013
        /// <summary>
        /// Temuan 5: Event lock dengan timestamp lebih awal dari _stateStart
        /// → event ditolak dengan Warning, _stateStart tidak mundur.
        /// Lock valid sesudahnya + unlock valid harus jalan normal.
        /// </summary>
        [Fact]
        public void OnScreenLocked_TimestampBeforeStateStart_IsRejected_StateStartUnchanged()
        {
            var writer = new MockJsonLStateWriter();
            var clock = new FakeClock(new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.FromHours(7)));
            var logger = new CapturingTestLogger();
            var machine = new WorkPulse.Service.StateMachine(writer, clock, logger);

            machine.StartBootLoginScreen();
            machine.OnUserLogon(clock.Now);
            machine.ApplyAgentEvent(clock.Now.AddMinutes(5), ComputerState.ActiveApp, "chrome.exe", "Chrome");

            var transitionCountBefore = writer.Transitions.Count;
            var stateStartBefore = clock.Now.AddMinutes(5);

            // Act: Lock dengan timestamp mundur (mis. WTSLogonTime basi 30 detik)
            var staleLockTime = clock.Now.AddMinutes(4).AddSeconds(30);
            machine.OnScreenLocked(staleLockTime);

            // Assert: Tidak ada transisi baru ditulis
            Assert.Equal(transitionCountBefore, writer.Transitions.Count);

            // Assert: Ada Warning log (pesan baru dari validasi awal, bukan dari CloseCurrent)
            Assert.Contains(logger.LogMessages, m => m.Contains("timestamp lock") && m.Contains("lebih awal dari state start"));

            // Assert: State masih ActiveApp (bukan Locked), _stateStart tidak berubah
            // Lock valid sesudahnya
            var validLockTime = clock.Now.AddMinutes(6);
            machine.OnScreenLocked(validLockTime);

            // Unlock valid
            var unlockTime = clock.Now.AddMinutes(10);
            machine.OnScreenUnlocked(unlockTime);

            // Assert: LOCKED interval utuh dari validLockTime ke unlockTime
            var lockedTransitions = writer.Transitions.Where(t => t.State == ComputerState.Locked).ToList();
            Assert.Single(lockedTransitions);
            Assert.Equal(validLockTime, lockedTransitions[0].Start);
            Assert.Equal(unlockTime, lockedTransitions[0].End);
        }

        /// <summary>
        /// Temuan 5: Event unlock dengan timestamp basi → ditolak, interval LOCKED tidak rusak.
        /// Unlock valid sesudahnya harus jalan normal.
        /// </summary>
        [Fact]
        public void OnScreenUnlocked_TimestampBeforeStateStart_IsRejected_LockedIntervalIntact()
        {
            var writer = new MockJsonLStateWriter();
            var clock = new FakeClock(new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.FromHours(7)));
            var logger = new CapturingTestLogger();
            var machine = new WorkPulse.Service.StateMachine(writer, clock, logger);

            machine.StartBootLoginScreen();
            machine.OnUserLogon(clock.Now);
            machine.ApplyAgentEvent(clock.Now.AddMinutes(1), ComputerState.ActiveApp, "chrome.exe", "Chrome");

            var lockTime = clock.Now.AddMinutes(5);
            machine.OnScreenLocked(lockTime);

            var transitionCountAfterLock = writer.Transitions.Count;

            // Act: Unlock dengan timestamp mundur (basi - sebelum lockTime!)
            var staleUnlockTime = clock.Now.AddMinutes(4).AddSeconds(30);
            machine.OnScreenUnlocked(staleUnlockTime);

            // Assert: Tidak ada transisi baru
            Assert.Equal(transitionCountAfterLock, writer.Transitions.Count);

            // Assert: Ada Warning log
            Assert.Contains(logger.LogMessages, m => m.Contains("timestamp unlock") && m.Contains("lebih awal dari state start"));

            // Act: Unlock yang valid sesudahnya
            var validUnlockTime = clock.Now.AddMinutes(10);
            machine.OnScreenUnlocked(validUnlockTime);

            // Assert: LOCKED interval utuh dari lockTime ke validUnlockTime
            var lockedTransitions = writer.Transitions.Where(t => t.State == ComputerState.Locked).ToList();
            Assert.Single(lockedTransitions);
            Assert.Equal(lockTime, lockedTransitions[0].Start);
            Assert.Equal(validUnlockTime, lockedTransitions[0].End);
        }

        /// <summary>
        /// Temuan 5: Event sleep dengan timestamp basi → ditolak, _stateStart tidak dimundurkan.
        /// Sleep valid sesudahnya harus jalan normal.
        /// Catatan: transisi yang ditulis adalah state yang BERAKHIR (ActiveApp),
        /// bukan state yang baru dimulai (SleepHibernate).
        /// </summary>
        [Fact]
        public void OnSystemSleep_TimestampBeforeStateStart_IsRejected()
        {
            var writer = new MockJsonLStateWriter();
            var clock = new FakeClock(new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.FromHours(7)));
            var logger = new CapturingTestLogger();
            var machine = new WorkPulse.Service.StateMachine(writer, clock, logger);

            machine.StartBootLoginScreen();
            machine.OnUserLogon(clock.Now);
            machine.ApplyAgentEvent(clock.Now.AddMinutes(1), ComputerState.ActiveApp, "chrome.exe", "Chrome");

            var transitionCountBefore = writer.Transitions.Count;
            var stateStartBefore = clock.Now.AddMinutes(1);

            // Act: Sleep dengan timestamp mundur
            var staleSleepTime = clock.Now.AddSeconds(30);
            machine.OnSystemSleep(staleSleepTime);

            // Assert: Tidak ada transisi baru
            Assert.Equal(transitionCountBefore, writer.Transitions.Count);

            // Assert: Ada Warning
            Assert.Contains(logger.LogMessages, m => m.Contains("timestamp sleep") && m.Contains("lebih awal dari state start"));

            // Act: Sleep yang valid
            var validSleepTime = clock.Now.AddMinutes(5);
            machine.OnSystemSleep(validSleepTime);

            // Assert: ActiveApp interval valid ditutup di validSleepTime
            // (transisi mencatat state yang BERAKHIR, yaitu ActiveApp)
            var activeTransitions = writer.Transitions.Where(t => t.State == ComputerState.ActiveApp).ToList();
            // Harus ada 2: satu dari ApplyAgentEvent, satu dari sleep
            Assert.Equal(2, activeTransitions.Count);
            Assert.Equal(stateStartBefore, activeTransitions[1].Start);
            Assert.Equal(validSleepTime, activeTransitions[1].End);
        }

        /// <summary>
        /// Temuan 5: Event wake dengan timestamp basi → ditolak.
        /// Wake valid sesudahnya harus jalan normal.
        /// Catatan: ActiveApp setelah wake dimulai di wakeTime (bukan sleepTime).
        /// SleepHibernate interval adalah sleepTime → wakeTime.
        /// ActiveApp interval BARU setelah wake belum ditutup (open interval).
        /// </summary>
        [Fact]
        public void OnSystemWake_TimestampBeforeStateStart_IsRejected()
        {
            var writer = new MockJsonLStateWriter();
            var clock = new FakeClock(new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.FromHours(7)));
            var logger = new CapturingTestLogger();
            var machine = new WorkPulse.Service.StateMachine(writer, clock, logger);

            machine.StartBootLoginScreen();
            machine.OnUserLogon(clock.Now);
            machine.ApplyAgentEvent(clock.Now.AddMinutes(1), ComputerState.ActiveApp, "chrome.exe", "Chrome");

            var sleepTime = clock.Now.AddMinutes(5);
            machine.OnSystemSleep(sleepTime);

            var transitionCountAfterSleep = writer.Transitions.Count;

            // Act: Wake dengan timestamp mundur (sebelum sleepTime)
            var staleWakeTime = clock.Now.AddMinutes(4).AddSeconds(30);
            machine.OnSystemWake(staleWakeTime);

            // Assert: Tidak ada transisi baru
            Assert.Equal(transitionCountAfterSleep, writer.Transitions.Count);

            // Assert: Ada Warning
            Assert.Contains(logger.LogMessages, m => m.Contains("timestamp wake") && m.Contains("lebih awal dari state start"));

            // Act: Wake yang valid
            var validWakeTime = clock.Now.AddMinutes(10);
            machine.OnSystemWake(validWakeTime);

            // Assert: SleepHibernate interval valid (sleepTime → validWakeTime)
            var sleepTransitions = writer.Transitions.Where(t => t.State == ComputerState.SleepHibernate).ToList();
            Assert.Single(sleepTransitions);
            Assert.Equal(sleepTime, sleepTransitions[0].Start);
            Assert.Equal(validWakeTime, sleepTransitions[0].End);

            // Assert: State machine kembali ke ActiveApp dengan _stateStart = validWakeTime
            // Verifikasi via state machine internal state (bukan via transitions list karena interval baru masih open)
            // Kita verifikasi dengan memanggil ApplyAgentEvent - seharusnya menutup interval dari validWakeTime
            var afterWake = validWakeTime.AddMinutes(1);
            machine.ApplyAgentEvent(afterWake, ComputerState.ActiveApp, "notepad.exe", "Notepad");

            // Sekarang harus ada transisi ActiveApp: validWakeTime → afterWake
            var activeTransitions = writer.Transitions.Where(t => t.State == ComputerState.ActiveApp).ToList();
            // Harus ada 3: 1) ApplyAgentEvent awal, 2) sleep menutup ActiveApp, 3) interval baru setelah wake
            Assert.Equal(3, activeTransitions.Count);
            Assert.Equal(validWakeTime, activeTransitions[2].Start);
            Assert.Equal(afterWake, activeTransitions[2].End);
        }

        /// <summary>
        /// Bug fix: Transisi pertama setelah Service start dengan timestamp basi
        /// (mis. DesktopIdle dari Temuan 7 dengan idle 2 jam) DITERIMA dengan
        /// waktu terima event (_clock.Now + 1 tick), BUKAN ditolak.
        /// Interval boot tertutup di waktu terima, state baru mulai di waktu terima.
        /// Test ini HARUS GAGAL di kode lama (event ditolak) dan LOLOS setelah perbaikan.
        /// </summary>
        [Fact]
        public void ApplyAgentEvent_FirstTransitionAfterBoot_WithStaleTimestamp_AcceptedWithClampedTime()
        {
            var writer = new MockJsonLStateWriter();
            var clock = new FakeClock(new DateTimeOffset(2026, 12, 23, 3, 44, 6, TimeSpan.FromHours(7))); // Service start 03:44:06
            var logger = new CapturingTestLogger();
            var machine = new WorkPulse.Service.StateMachine(writer, clock, logger);

            machine.StartBootLoginScreen(); // _stateStart = 03:44:06, state = BootLoginScreen

            // Act: Agent mengirim event DesktopIdle dengan timestamp basi (idle 2 jam = 01:43:19)
            // Timestamp ini lebih awal dari _stateStart (03:44:06)
            var staleTimestamp = new DateTimeOffset(2026, 12, 23, 1, 43, 19, TimeSpan.FromHours(7)); // 01:43:19
            machine.ApplyAgentEvent(staleTimestamp, ComputerState.DesktopIdle, "SYSTEM", "Desktop Idle");

            // Assert: Event DITERIMA (bukan ditolak)
            var transitions = writer.Transitions;
            Assert.Single(transitions);

            var transition = transitions[0];
            // Interval boot: 03:44:06 → waktu terima + 1 tick (dijepit dari stale timestamp)
            // Title adalah state SAAT INI (BootLoginScreen -> "Windows Sign-in"), bukan state berikutnya
            Assert.Equal(ComputerState.BootLoginScreen, transition.State);
            Assert.Equal(clock.Now, transition.Start); // _stateStart saat StartBootLoginScreen
            Assert.Equal(clock.Now.AddTicks(1), transition.End);   // Dijepit ke waktu terima + 1 tick
            Assert.Equal(0, transition.Dur);           // Durasi 0 karena 1 tick < 1 detik
            Assert.Equal("Windows Sign-in", transition.Title); // Title state saat ini (BootLoginScreen)

            // State baru: DesktopIdle mulai di waktu terima + 1 tick
            Assert.Equal(ComputerState.DesktopIdle, machine.GetCurrentStateForTest());
            Assert.Equal(clock.Now.AddTicks(1), machine.GetStateStartForTest()); // _stateStart = waktu terima + 1 tick
            Assert.Equal("SYSTEM", transition.App);

            // Assert: Ada log Info tentang clamping
            Assert.Contains(logger.LogMessages, m => m.Contains("transisi pertama (BootLoginScreen)") && m.Contains("Dijepit ke waktu terima"));
        }

        /// <summary>
        /// Perbaikan 1 (audit 2026-12-25): event DesktopIdle basi di tengah jalan
        /// (state sudah bukan BootLoginScreen) DIJEPIT ke _stateStart dan diterapkan,
        /// bukan ditolak — penolakan permanen inilah yang membuat sesi pasif
        /// tercatat Aktif berjam-jam. Event ActiveApp basi TETAP ditolak.
        /// </summary>
        [Fact]
        public void ApplyAgentEvent_MidSession_WithStaleTimestamp_IdleClamped_AppStillRejected()
        {
            var writer = new MockJsonLStateWriter();
            var clock = new FakeClock(new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.FromHours(7)));
            var logger = new CapturingTestLogger();
            var machine = new WorkPulse.Service.StateMachine(writer, clock, logger);

            machine.StartBootLoginScreen();
            machine.OnUserLogon(clock.Now); // state → ActiveApp, _stateStart = 08:00:00
            machine.ApplyAgentEvent(clock.Now.AddMinutes(1), ComputerState.ActiveApp, "chrome.exe", "Chrome");

            var transitionCountBefore = writer.Transitions.Count;
            var stateStartBefore = clock.Now.AddMinutes(1);

            // Act: event DesktopIdle basi di tengah jalan (timestamp = waktu input
            // terakhir, 30 detik sebelum _stateStart)
            var staleTimestamp = clock.Now.AddSeconds(30); // 30 detik sebelum _stateStart
            var idleResult = machine.ApplyAgentEvent(staleTimestamp, ComputerState.DesktopIdle, "SYSTEM", "Idle");

            // Assert: event DesktopIdle DITERIMA (dijepit ke _stateStart)
            Assert.True(idleResult.Applied);
            Assert.Equal(ComputerState.DesktopIdle, machine.GetCurrentStateForTest());
            Assert.Equal(stateStartBefore, machine.GetStateStartForTest());
            Assert.Equal(transitionCountBefore, writer.Transitions.Count); // CloseCurrent no-op

            // Assert: ada log Info tentang clamping
            Assert.Contains(logger.LogMessages, m => m.Contains("DesktopIdle") && m.Contains("Dijepit ke state start"));

            // Act: event ActiveApp basi yang sama TETAP ditolak
            var appResult = machine.ApplyAgentEvent(staleTimestamp, ComputerState.ActiveApp, "chrome.exe", "Chrome");

            // Assert: event ActiveApp DITOLAK, state tidak berubah
            Assert.False(appResult.Applied);
            Assert.Equal("ignored_stale_timestamp", appResult.ErrorCode);
            Assert.Equal(ComputerState.DesktopIdle, machine.GetCurrentStateForTest());
            Assert.Equal(stateStartBefore, machine.GetStateStartForTest());
            Assert.Equal(transitionCountBefore, writer.Transitions.Count);
        }

        /// <summary>
        /// Regresi: Event normal (timestamp >= _stateStart) tetap diproses seperti biasa.
        /// </summary>
        [Fact]
        public void ApplyAgentEvent_NormalTimestamp_StillProcessed()
        {
            var writer = new MockJsonLStateWriter();
            var clock = new FakeClock(new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.FromHours(7)));
            var logger = new CapturingTestLogger();
            var machine = new WorkPulse.Service.StateMachine(writer, clock, logger);

            machine.StartBootLoginScreen();
            machine.OnUserLogon(clock.Now);
            machine.ApplyAgentEvent(clock.Now.AddMinutes(1), ComputerState.ActiveApp, "chrome.exe", "Chrome");

            var transitionCountBefore = writer.Transitions.Count;

            // Act: Event normal dengan timestamp >= _stateStart
            var normalTimestamp = clock.Now.AddMinutes(5);
            machine.ApplyAgentEvent(normalTimestamp, ComputerState.DesktopIdle, "SYSTEM", "Idle");

            // Assert: Event DIPROSES
            Assert.Equal(transitionCountBefore + 1, writer.Transitions.Count);

            var transition = writer.Transitions.Last();
            Assert.Equal(ComputerState.ActiveApp, transition.State); // state yang BERAKHIR
            Assert.Equal(clock.Now.AddMinutes(1), transition.Start);
            Assert.Equal(normalTimestamp, transition.End);
        }

        /// <summary>
        /// Agent event during SleepHibernate: ignored, state unchanged.
        /// </summary>
        [Fact]
        public void AgentEvent_DuringSleepHibernate_Ignored()
        {
            var writer = new MockJsonLStateWriter();
            var clock = new FakeClock(new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.FromHours(7)));
            var logger = new CapturingTestLogger();
            var machine = new WorkPulse.Service.StateMachine(writer, clock, logger);
            machine.StartBootLoginScreen();
            machine.OnUserLogon(clock.Now);
            machine.ApplyAgentEvent(clock.Now.AddMinutes(1), ComputerState.ActiveApp, "chrome.exe", "Chrome");

            var sleepTime = clock.Now.AddMinutes(5);
            machine.OnSystemSleep(sleepTime);

            var transitionCountBefore = writer.Transitions.Count;

            var eventTime = sleepTime.AddMinutes(2);
            var result = machine.ApplyAgentEvent(eventTime, ComputerState.DesktopIdle, "SYSTEM", "Idle");
            Assert.False(result.Applied);
            Assert.Equal("sleep_hibernate", result.IgnoreReason);

            Assert.Equal(transitionCountBefore, writer.Transitions.Count);
            Assert.Equal(ComputerState.SleepHibernate, machine.GetCurrentStateForTest());
        }

        /// <summary>
        /// Sleep → immediate lock → wake → unlock: sleep_hibernate penuh, locked, lalu ActiveApp.
        /// </summary>
        [Fact]
        public void Sleep_ThenImmediateLock_ThenWake_ThenUnlock_RecordsFullSleepThenLocked()
        {
            var writer = new MockJsonLStateWriter();
            var clock = new FakeClock(new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.FromHours(7)));
            var logger = new CapturingTestLogger();
            var machine = new WorkPulse.Service.StateMachine(writer, clock, logger);
            machine.StartBootLoginScreen();
            machine.OnUserLogon(clock.Now);
            machine.ApplyAgentEvent(clock.Now.AddMinutes(1), ComputerState.ActiveApp, "chrome.exe", "Chrome");

            var sleepTime = clock.Now.AddMinutes(5);
            machine.OnSystemSleep(sleepTime);
            var lockTime = sleepTime.AddMilliseconds(4);
            machine.OnScreenLocked(lockTime);
            var wakeTime = sleepTime.AddSeconds(35);
            machine.OnSystemWake(wakeTime);
            var unlockTime = wakeTime.AddSeconds(7);
            machine.OnScreenUnlocked(unlockTime);

            var sleepTrans = writer.Transitions.Where(t => t.State == ComputerState.SleepHibernate).ToList();
            Assert.Single(sleepTrans);
            Assert.Equal(sleepTime, sleepTrans[0].Start);
            Assert.Equal(wakeTime, sleepTrans[0].End);
            Assert.Equal(35, sleepTrans[0].Dur);

            var lockedTrans = writer.Transitions.Where(t => t.State == ComputerState.Locked).ToList();
            Assert.Single(lockedTrans);
            Assert.Equal(wakeTime, lockedTrans[0].Start);
            Assert.Equal(unlockTime, lockedTrans[0].End);
            Assert.Equal(7, lockedTrans[0].Dur);

            Assert.Equal(ComputerState.ActiveApp, machine.GetCurrentStateForTest());
        }

        /// <summary>
        /// REGRESI: lock → tidur → lock saat tidur → wake → unlock harus kembali ke
        /// state sebelum lock pertama (ActiveApp), bukan macet di Locked.
        /// Sebelum perbaikan, OnSystemWake menimpa _stateBeforeLock dengan Locked
        /// (state saat tidur), sehingga unlock memulihkan ke Locked dan mesin macet
        /// (event Agent sesudahnya pun diabaikan guard Locked).
        /// </summary>
        [Fact]
        public void Lock_Sleep_LockDuringSleep_Wake_Unlock_RestoresPreLockState()
        {
            var writer = new MockJsonLStateWriter();
            var clock = new FakeClock(new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.FromHours(7)));
            var logger = new CapturingTestLogger();
            var machine = new WorkPulse.Service.StateMachine(writer, clock, logger);
            machine.StartBootLoginScreen();
            machine.OnUserLogon(clock.Now);
            machine.ApplyAgentEvent(clock.Now.AddMinutes(1), ComputerState.ActiveApp, "chrome.exe", "Chrome");

            // Kunci dulu (Win+L), lalu tidur — seperti tutup lid saat sudah terkunci
            var lockTime = clock.Now.AddMinutes(2);
            machine.OnScreenLocked(lockTime);
            Assert.Equal(ComputerState.Locked, machine.GetCurrentStateForTest());

            var sleepTime = clock.Now.AddMinutes(3);
            machine.OnSystemSleep(sleepTime);
            Assert.Equal(ComputerState.SleepHibernate, machine.GetCurrentStateForTest());

            // Lock event saat tidur (Windows mengunci lagi saat suspend)
            machine.OnScreenLocked(sleepTime.AddMilliseconds(4));

            var wakeTime = clock.Now.AddMinutes(10);
            machine.OnSystemWake(wakeTime);
            Assert.Equal(ComputerState.Locked, machine.GetCurrentStateForTest());

            // Buka kunci — harus kembali ke ActiveApp, bukan macet di Locked
            var unlockTime = clock.Now.AddMinutes(11);
            machine.OnScreenUnlocked(unlockTime);
            Assert.Equal(ComputerState.ActiveApp, machine.GetCurrentStateForTest());
            Assert.Equal(unlockTime, machine.GetStateStartForTest());

            // Event Agent sesudah unlock harus diterima lagi (bukan IgnoredLocked)
            var result = machine.ApplyAgentEvent(unlockTime.AddMinutes(1), ComputerState.ActiveApp, "notepad.exe", "Notepad");
            Assert.True(result.Applied);
            Assert.Equal(ComputerState.ActiveApp, machine.GetCurrentStateForTest());
        }

        /// <summary>
        /// Sleep without lock → wake: restore ActiveApp.
        /// </summary>
        [Fact]
        public void Sleep_WithoutLock_ThenWake_RestoresPreviousState()
        {
            var writer = new MockJsonLStateWriter();
            var clock = new FakeClock(new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.FromHours(7)));
            var logger = new CapturingTestLogger();
            var machine = new WorkPulse.Service.StateMachine(writer, clock, logger);
            machine.StartBootLoginScreen();
            machine.OnUserLogon(clock.Now);
            machine.ApplyAgentEvent(clock.Now.AddMinutes(1), ComputerState.ActiveApp, "chrome.exe", "Chrome");

            var sleepTime = clock.Now.AddMinutes(5);
            machine.OnSystemSleep(sleepTime);
            var wakeTime = sleepTime.AddMinutes(10);
            machine.OnSystemWake(wakeTime);

            Assert.Single(writer.Transitions.Where(t => t.State == ComputerState.SleepHibernate));
            Assert.Equal(ComputerState.ActiveApp, machine.GetCurrentStateForTest());
        }

        /// <summary>
        /// Lock → unlock without sleep: normal behavior (regresi).
        /// </summary>
        [Fact]
        public void Lock_ThenUnlock_WithoutSleep_NormalBehavior()
        {
            var writer = new MockJsonLStateWriter();
            var clock = new FakeClock(new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.FromHours(7)));
            var logger = new CapturingTestLogger();
            var machine = new WorkPulse.Service.StateMachine(writer, clock, logger);
            machine.StartBootLoginScreen();
            machine.OnUserLogon(clock.Now);
            machine.ApplyAgentEvent(clock.Now.AddMinutes(1), ComputerState.ActiveApp, "chrome.exe", "Chrome");

            var lockTime = clock.Now.AddMinutes(5);
            machine.OnScreenLocked(lockTime);
            var unlockTime = lockTime.AddMinutes(3);
            machine.OnScreenUnlocked(unlockTime);

            var lockedTrans = writer.Transitions.Where(t => t.State == ComputerState.Locked).ToList();
            Assert.Single(lockedTrans);
            Assert.Equal(lockTime, lockedTrans[0].Start);
            Assert.Equal(unlockTime, lockedTrans[0].End);
            Assert.Equal(ComputerState.ActiveApp, machine.GetCurrentStateForTest());
        }

        /// <summary>
        /// Shutdown cancellation: activity after ≥5 detik grace period resets timeline,
        /// dan shutdown kedua dapat menulis marker lagi (idempotent reset).
        /// Test ini HARUS GAGAL di kode sekarang (early return memblokir shutdown kedua)
        /// dan LOLOS setelah perbaikan.
        /// </summary>
        [Fact]
        public async Task Shutdown_Cancelled_ThenActivity_RecoversTimeline()
        {
            var writer = new MockJsonLStateWriter();
            var clock = new FakeClock(new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.FromHours(7)));
            var logger = new CapturingTestLogger();
            var machine = new WorkPulse.Service.StateMachine(writer, clock, logger);
            machine.StartBootLoginScreen();
            machine.OnUserLogon(clock.Now);
            machine.ApplyAgentEvent(clock.Now.AddMinutes(1), ComputerState.ActiveApp, "chrome.exe", "Chrome");

            var shutdownTime = clock.Now.AddMinutes(10);
            await machine.OnSystemShutdownAsync(shutdownTime);
            Assert.Contains(writer.Transitions, t => t.State == ComputerState.Shutdown);
            var shutdownMarkerCount1 = writer.Transitions.Count(t => t.State == ComputerState.Shutdown);
            Assert.Equal(1, shutdownMarkerCount1);

            // Simulate shutdown cancelled: activity resumes after grace period ≥ 5 detik
            var activityTime = shutdownTime.AddMinutes(6);
            var result = machine.ApplyAgentEvent(activityTime, ComputerState.ActiveApp, "notepad.exe", "Notepad");
            Assert.True(result.Applied);
            Assert.Equal(ComputerState.ActiveApp, machine.GetCurrentStateForTest());
            Assert.Equal(activityTime, machine.GetStateStartForTest());

            // Shutdown kedua harus dapat menulis marker lagi (karena _shutdownWritten di-reset)
            var shutdownTime2 = activityTime.AddMinutes(2);
            await machine.OnSystemShutdownAsync(shutdownTime2);
            var shutdownMarkerCount2 = writer.Transitions.Count(t => t.State == ComputerState.Shutdown);
            Assert.Equal(2, shutdownMarkerCount2);
        }

        /// <summary>
        /// Shutdown idempotent: memanggil OnSystemShutdownAsync dua kali tanpa aktivitas
        /// di antara → hanya satu marker shutdown yang ditulis (_shutdownWritten mencegah duplikat).
        /// </summary>
        [Fact]
        public async Task Shutdown_TwiceWithoutActivity_OnlyOneMarkerWritten()
        {
            var writer = new MockJsonLStateWriter();
            var clock = new FakeClock(new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.FromHours(7)));
            var logger = new CapturingTestLogger();
            var machine = new WorkPulse.Service.StateMachine(writer, clock, logger);
            machine.StartBootLoginScreen();
            machine.OnUserLogon(clock.Now);

            var shutdownTime1 = clock.Now.AddMinutes(10);
            await machine.OnSystemShutdownAsync(shutdownTime1);
            Assert.Equal(1, writer.Transitions.Count(t => t.State == ComputerState.Shutdown));

            // Shutdown kedua tanpa aktivitas di antara → tidak boleh menulis marker baru
            var shutdownTime2 = clock.Now.AddMinutes(11);
            await machine.OnSystemShutdownAsync(shutdownTime2);
            Assert.Equal(1, writer.Transitions.Count(t => t.State == ComputerState.Shutdown));
        }
    }
}