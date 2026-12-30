using Microsoft.Extensions.Logging.Abstractions;
using WorkPulse.Core.Domain;
using WorkPulse.Core.Storage;
using WorkPulse.Service;
using Xunit;

namespace WorkPulse.Service.Tests;

/// <summary>
/// WP-SRVC-001 (M-C1, Tinggi): interval terbuka tidak boleh hilang saat
/// Service berhenti. Penutupan terjadi di finally worker + StopAsync +
/// Dispose StateMachine — tanpa marker SHUTDOWN (berhenti Service bukan
/// shutdown OS; marker tetap eksklusif milik jalur shutdown OS).
/// Semua tes berjalan di Linux (StateMachine murni .NET, tanpa API Windows).
/// </summary>
public sealed class StateMachineStopTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 27, 10, 0, 0, TimeSpan.FromHours(7));

    private static (StateMachine Machine, MockJsonLStateWriter Writer, FakeClock Clock) CreateMachine()
    {
        var writer = new MockJsonLStateWriter();
        var clock = new FakeClock(T0);
        var machine = new StateMachine(writer, clock, NullLogger<StateMachine>.Instance);
        return (machine, writer, clock);
    }

    /// <summary>Buka interval ActiveApp chrome.exe mulai T0+2 menit.</summary>
    private static void OpenActiveAppInterval(StateMachine machine)
    {
        machine.ApplyAgentEvent(T0.AddMinutes(2), ComputerState.ActiveApp, "chrome.exe", "Google Chrome");
    }

    /// <summary>
    /// Inti M-C1: Dispose menutup interval terbuka — interval terakhir
    /// tercatat lengkap ([T0+2, T0+10), Dur 480), tanpa marker SHUTDOWN.
    /// Sebelum perbaikan, Dispose hanya menandai _disposed dan interval
    /// ini hilang.
    /// </summary>
    [Fact]
    public void Dispose_ClosesOpenInterval()
    {
        var (machine, writer, clock) = CreateMachine();
        OpenActiveAppInterval(machine);
        clock.Now = T0.AddMinutes(10);

        machine.Dispose();

        Assert.Equal(2, writer.Transitions.Count);
        var last = writer.Transitions[1];
        Assert.Equal(ComputerState.ActiveApp, last.State);
        Assert.Equal("chrome.exe", last.App);
        Assert.Equal(T0.AddMinutes(2), last.Start);
        Assert.Equal(T0.AddMinutes(10), last.End);
        Assert.Equal(480, last.Dur);
        Assert.DoesNotContain(writer.Transitions, t => t.State == ComputerState.Shutdown);
    }

    /// <summary>
    /// CloseOpenInterval idempotent: panggilan kedua (mis. Dispose setelah
    /// finally worker) tidak menulis interval dua kali.
    /// </summary>
    [Fact]
    public void CloseOpenInterval_IsIdempotent()
    {
        var (machine, writer, clock) = CreateMachine();
        OpenActiveAppInterval(machine);
        clock.Now = T0.AddMinutes(10);

        machine.CloseOpenInterval(clock.Now);
        machine.CloseOpenInterval(clock.Now);
        machine.Dispose();

        Assert.Equal(2, writer.Transitions.Count);
    }

    /// <summary>
    /// Jalur shutdown OS sudah menulis interval + marker → penutupan saat
    /// stop tidak boleh menulis apa pun lagi (tidak ada interval Shutdown
    /// duplikat setelah marker).
    /// </summary>
    [Fact]
    public async Task CloseOpenInterval_AfterShutdownMarker_DoesNotWriteAgain()
    {
        var (machine, writer, _) = CreateMachine();
        OpenActiveAppInterval(machine);

        await machine.OnSystemShutdownAsync(T0.AddMinutes(10));
        var countAfterShutdown = writer.Transitions.Count;
        Assert.Equal(3, countAfterShutdown); // boot + ActiveApp + marker SHUTDOWN

        machine.CloseOpenInterval(T0.AddMinutes(11));
        machine.Dispose();

        Assert.Equal(3, writer.Transitions.Count);
    }

    /// <summary>
    /// End ≤ start (mis. Service berhenti seketika setelah start) tidak
    /// menulis baris apa pun.
    /// </summary>
    [Fact]
    public void CloseOpenInterval_WithEndAtOrBeforeStart_WritesNothing()
    {
        var (machine, writer, _) = CreateMachine();

        machine.CloseOpenInterval(T0);
        machine.Dispose();

        Assert.Empty(writer.Transitions);
    }

    /// <summary>
    /// Gagal tulis di Dispose tidak boleh melempar (shutdown Service tidak
    /// boleh crash karena JSONL), dan Dispose kedua tetap aman.
    /// </summary>
    [Fact]
    public void Dispose_WhenWriteFails_DoesNotThrow()
    {
        var writer = new FlakyWriter();
        var clock = new FakeClock(T0);
        var machine = new StateMachine(writer, clock, NullLogger<StateMachine>.Instance);
        OpenActiveAppInterval(machine);
        writer.FailNextWrite = true;
        clock.Now = T0.AddMinutes(10);

        var ex = Record.Exception(() => machine.Dispose());
        Assert.Null(ex);
        Assert.Single(writer.Transitions); // hanya boot; penutupan gagal

        ex = Record.Exception(() => machine.Dispose());
        Assert.Null(ex);
    }

    /// <summary>
    /// Gagal tulis di CloseOpenInterval melempar (agar pemanggil bisa
    /// retry di StopAsync/Dispose) dan TIDAK menandai interval tertutup —
    /// percobaan berikut berhasil menulis interval yang sama.
    /// </summary>
    [Fact]
    public void CloseOpenInterval_WhenWriteFails_ThrowsAndAllowsRetry()
    {
        var writer = new FlakyWriter();
        var clock = new FakeClock(T0);
        var machine = new StateMachine(writer, clock, NullLogger<StateMachine>.Instance);
        OpenActiveAppInterval(machine);
        writer.FailNextWrite = true;
        clock.Now = T0.AddMinutes(10);

        Assert.Throws<IOException>(() => machine.CloseOpenInterval(clock.Now));
        Assert.Single(writer.Transitions); // hanya boot; penutupan gagal

        machine.CloseOpenInterval(clock.Now);
        Assert.Equal(2, writer.Transitions.Count);
        Assert.Equal(T0.AddMinutes(10), writer.Transitions[1].End);
    }

    private sealed class FlakyWriter : IJsonLStateWriter
    {
        public bool FailNextWrite { get; set; }
        public List<StateTransition> Transitions { get; } = new();

        public Task WriteTransitionAsync(StateTransition transition, CancellationToken cancellationToken = default)
        {
            if (FailNextWrite)
            {
                FailNextWrite = false;
                throw new IOException("disk penuh sesaat (simulasi)");
            }
            Transitions.Add(transition);
            return Task.CompletedTask;
        }

        public Task WriteTransitionsAsync(IReadOnlyList<StateTransition> transitions, CancellationToken cancellationToken = default)
        {
            Transitions.AddRange(transitions);
            return Task.CompletedTask;
        }

        public void Dispose()
        {
        }
    }
}
