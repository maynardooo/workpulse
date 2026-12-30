using System;
using System.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using WorkPulse.Core.Domain;
using Xunit;

namespace WorkPulse.Service.Tests;

/// <summary>
/// Perbaikan 1 (audit 2026-12-25, temuan Tinggi): event DesktopIdle yang
/// timestamp-nya (waktu input terakhir) lebih awal dari _stateStart harus
/// dijepit ke _stateStart dan diterapkan — bukan ditolak permanen sebagai
/// IgnoredStaleTimestamp, yang membuat sesi pasif berjam-jam tercatat Aktif.
///
/// Skenario pemicu: judul/aplikasi berubah SETELAH input terakhir (autoplay
/// YouTube ganti episode, badge notifikasi berubah) sehingga _stateStart
/// (stempel waktu capture) maju melewati waktu input terakhir; setiap event
/// idle berikutnya membawa timestamp yang sama dan selalu ditolak.
/// </summary>
public sealed class StateMachineStaleIdleTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 25, 13, 0, 0, TimeSpan.FromHours(7));

    private static WorkPulse.Service.StateMachine CreateMachine(MockJsonLStateWriter writer, FakeClock clock)
        => new(writer, clock, NullLogger<WorkPulse.Service.StateMachine>.Instance);

    /// <summary>
    /// Menyiapkan mesin pada state ActiveApp yang _stateStart-nya sudah maju
    /// melewati waktu input terakhir: input terakhir T0, lalu judul berubah
    /// pada T0+5 dtk tanpa input baru (event ActiveApp distempel waktu capture).
    /// Mengembalikan (machine, writer, stateStart).
    /// </summary>
    private static (WorkPulse.Service.StateMachine Machine, MockJsonLStateWriter Writer, DateTimeOffset StateStart) SetupActivePastLastInput()
    {
        var writer = new MockJsonLStateWriter();
        var clock = new FakeClock(T0);
        var machine = CreateMachine(writer, clock);

        machine.StartBootLoginScreen();
        machine.OnUserLogon(T0); // _stateStart = T0, ActiveApp

        var titleChange = T0.AddSeconds(5);
        var applied = machine.ApplyAgentEvent(titleChange, ComputerState.ActiveApp, "chrome.exe", "RAINBOW RUBY");
        Assert.True(applied.Applied);

        return (machine, writer, titleChange);
    }

    /// <summary>
    /// Event DesktopIdle dengan timestamp 2 dtk sebelum _stateStart (di sini
    /// 5 dtk: waktu input terakhir T0 vs _stateStart T0+5 dtk) harus Applied
    /// dan idle mulai tepat di _stateStart — bukan IgnoredStaleTimestamp.
    /// </summary>
    [Fact]
    public void StaleDesktopIdle_IsClampedToStateStart_Applied()
    {
        var (machine, writer, stateStart) = SetupActivePastLastInput();

        // Act: Agent mendeteksi idle; timestamp event = waktu input terakhir (T0),
        // 5 dtk SEBELUM _stateStart.
        var result = machine.ApplyAgentEvent(T0, ComputerState.DesktopIdle, "chrome.exe", "RAINBOW RUBY");

        Assert.True(result.Applied);
        Assert.Null(result.ErrorCode);
        Assert.Equal(ComputerState.DesktopIdle, machine.GetCurrentStateForTest());
        // Idle mulai tepat di _stateStart; interval aktif [T0, T0+5 dtk] sudah
        // tertulis saat pergantian judul, dan CloseCurrent(_stateStart) adalah
        // no-op sehingga tidak ada baris JSONL baru.
        Assert.Equal(stateStart, machine.GetStateStartForTest());
        Assert.Single(writer.Transitions);
        var written = writer.Transitions.Single();
        Assert.Equal(ComputerState.ActiveApp, written.State);
        Assert.Equal(T0, written.Start);
        Assert.Equal(stateStart, written.End);
    }

    /// <summary>
    /// Ganti judul saat idle: event DesktopIdle berikutnya (judul baru,
    /// timestamp tetap waktu input terakhir yang basi) harus tetap Applied,
    /// judul interval idle diperbarui, _stateStart tidak mundur, dan tidak
    /// ada baris JSONL baru (waktu ganti judul saat idle tidak diketahui).
    /// </summary>
    [Fact]
    public void TitleChangeDuringIdle_WithStaleTimestamp_Applied()
    {
        var (machine, writer, stateStart) = SetupActivePastLastInput();
        var idle = machine.ApplyAgentEvent(T0, ComputerState.DesktopIdle, "chrome.exe", "RAINBOW RUBY");
        Assert.True(idle.Applied);

        // Act: autoplay ganti episode saat idle; timestamp tetap T0 (basi).
        var retitle = machine.ApplyAgentEvent(T0, ComputerState.DesktopIdle, "chrome.exe", "RAINBOW RUBY Special");

        Assert.True(retitle.Applied);
        Assert.Null(retitle.ErrorCode);
        Assert.Equal(ComputerState.DesktopIdle, machine.GetCurrentStateForTest());
        Assert.Equal(stateStart, machine.GetStateStartForTest());
        Assert.Single(writer.Transitions); // tidak ada baris baru
        Assert.Equal("RAINBOW RUBY Special", machine.GetCurrentSnapshot().Title);
    }

    /// <summary>
    /// Kontrol negatif: clamp hanya berlaku untuk DesktopIdle. Event ActiveApp
    /// yang basi tetap ditolak seperti biasa.
    /// </summary>
    [Fact]
    public void StaleActiveApp_StillRejected()
    {
        var (machine, _, stateStart) = SetupActivePastLastInput();

        var result = machine.ApplyAgentEvent(T0, ComputerState.ActiveApp, "chrome.exe", "Judul Lama");

        Assert.False(result.Applied);
        Assert.Equal("ignored_stale_timestamp", result.ErrorCode);
        Assert.Equal(ComputerState.ActiveApp, machine.GetCurrentStateForTest());
        Assert.Equal(stateStart, machine.GetStateStartForTest());
    }
}
