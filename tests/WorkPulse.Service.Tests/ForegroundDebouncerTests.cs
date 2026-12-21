using System;
using WorkPulse.Agent;
using WorkPulse.Core.Domain;
using Xunit;

namespace WorkPulse.Service.Tests;

/// <summary>
/// Pengujian <see cref="ForegroundDebouncer"/>: verifikasi bahwa transisi
/// <c>ACTIVE_APP</c> hanya dikirim setelah jendela stabil selama 2 detik.
/// </summary>
public sealed class ForegroundDebouncerTests
{
    private const string Chrome = "chrome.exe";
    private const string Notepad = "notepad.exe";
    private const string Calculator = "Calculator.exe";
    private const string LockApp = "LockApp.exe";

    private static readonly DateTimeOffset T0 = new(2026, 12, 22, 1, 59, 56, TimeSpan.FromHours(7));

    /// <summary>
    /// Kasus 1: Ganti app saat aktif. Setelah stabil 2 detik, transisi ACTIVE_APP
    /// terkirim. Sebelum 2 detik, tidak ada transisi.
    /// </summary>
    [Fact]
    public void SwitchApp_After2Seconds_ActiveAppTransitionSent()
    {
        var d = new ForegroundDebouncer();

        // Tick 0: ganti ke Chrome
        var r0 = d.Process(ComputerState.ActiveApp, Chrome, "Document", T0);
        Assert.Null(r0); // belum cukup lama

        // Tick 1: masih Chrome, 1 detik kemudian
        var r1 = d.Process(ComputerState.ActiveApp, Chrome, "Document", T0.AddSeconds(1));
        Assert.Null(r1); // debounce belum matang

        // Tick 2: masih Chrome, 2 detik kemudian -> debounce matang, ACTIVE_APP terkirim
        var r2 = d.Process(ComputerState.ActiveApp, Chrome, "Document", T0.AddSeconds(2));
        Assert.NotNull(r2);
        Assert.Equal(ComputerState.ActiveApp, r2.Value.State);
        Assert.Equal(Chrome, r2.Value.App);
        Assert.Equal("Document", r2.Value.Title);
    }

    /// <summary>
    /// Kasus 2: Idle→aktif dengan app sama. Saat idle, lastForegroundApp null.
    /// Kembali ke ActiveApp dengan app yang sama dianggap perubahan (string vs null),
    /// timer mulai, setelah 2 detik transisi terkirim (DesktopIdle → ActiveApp).
    /// </summary>
    [Fact]
    public void IdleToActive_SameApp_ActiveAppTransitionSent()
    {
        var d = new ForegroundDebouncer();

        // Tick 0: DesktopIdle (app "SYSTEM") - langsung terkirim (tidak ada debounce untuk non-ActiveApp)
        var rIdle = d.Process(ComputerState.DesktopIdle, "SYSTEM", "", T0);
        Assert.NotNull(rIdle);
        Assert.Equal(ComputerState.DesktopIdle, rIdle.Value.State);

        // Tick 1: kembali ke ActiveApp dengan app "chrome.exe" (beda dari null)
        // namun baru 1 detik, belum terkirim
        var r1 = d.Process(ComputerState.ActiveApp, Chrome, "Document", T0.AddMinutes(1));
        Assert.Null(r1);

        // Tick 2: 2 detik stabil -> ACTIVE_APP terkirim
        var r2 = d.Process(ComputerState.ActiveApp, Chrome, "Document", T0.AddMinutes(1).AddSeconds(2));
        Assert.NotNull(r2);
        Assert.Equal(ComputerState.ActiveApp, r2.Value.State);
        Assert.Equal(Chrome, r2.Value.App);
    }

    /// <summary>
    /// Kasus 3: Jendela yang hanya muncul < 2 detik tidak dilaporkan.
    /// </summary>
    [Fact]
    public void WindowLessThan2Seconds_NotReported()
    {
        var d = new ForegroundDebouncer();

        // Tick 0: Calculator muncul
        var r0 = d.Process(ComputerState.ActiveApp, Calculator, "Kalkulator", T0);
        Assert.Null(r0);

        // Tick 1: masih Calculator, 1,5 detik kemudian -> belum matang
        var r1 = d.Process(ComputerState.ActiveApp, Calculator, "Kalkulator", T0.AddSeconds(1.5));
        Assert.Null(r1);

        // Tutup Calculator (kembali ke idle / tidak ada ActiveApp)
        var rIdle = d.Process(ComputerState.DesktopIdle, "SYSTEM", "", T0.AddSeconds(1.6));
        Assert.NotNull(rIdle);
        Assert.Equal(ComputerState.DesktopIdle, rIdle.Value.State);
    }

    /// <summary>
    /// Kasus 4: Lock screen (LockApp.exe) tidak dilaporkan sebagai ActiveApp.
    /// </summary>
    [Fact]
    public void LockScreen_NotReportedAsActiveApp()
    {
        var d = new ForegroundDebouncer();

        // Tick 0: LockApp sebagai foreground
        var r0 = d.Process(ComputerState.ActiveApp, LockApp, "Windows Default Lock Screen", T0);
        Assert.Null(r0);

        // Tick 1: masih LockApp, 5 detik kemudian -> tetap tidak ada transisi
        var r1 = d.Process(ComputerState.ActiveApp, LockApp, "Windows Default Lock Screen", T0.AddSeconds(5));
        Assert.Null(r1);
    }

    /// <summary>
    /// Kasus 5: Setelah transisi terkirim, app yang sama tidak menyebabkan duplikasi
    /// (dedup masih bekerja).
    /// </summary>
    [Fact]
    public void SameAppAfterTransition_NoDuplicate()
    {
        var d = new ForegroundDebouncer();

        // Tick 0: Chrome muncul
        var r0 = d.Process(ComputerState.ActiveApp, Chrome, "Document", T0);
        Assert.Null(r0);

        // Tick 2: 2 detik, ACTIVE_APP terkirim
        var r2 = d.Process(ComputerState.ActiveApp, Chrome, "Document", T0.AddSeconds(2));
        Assert.NotNull(r2);

        // Tick 5: masih Chrome, tidak ada transisi baru
        var r5 = d.Process(ComputerState.ActiveApp, Chrome, "Document", T0.AddSeconds(5));
        Assert.Null(r5);
    }
}