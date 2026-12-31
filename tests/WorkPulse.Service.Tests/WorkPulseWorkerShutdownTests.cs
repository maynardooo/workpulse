using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Win32;
using WorkPulse.Core.Collection;
using WorkPulse.Core.Domain;
using WorkPulse.Core.Storage;
using WorkPulse.Service;
using WorkPulse.Service.Agent;
using WorkPulse.Service.Configuration;
using WorkPulse.Service.IPC;
using WorkPulse.Service.Session;
using WorkPulse.Service.Uploader;
using Xunit;

namespace WorkPulse.Service.Tests;

/// <summary>
/// Pengujian handler shutdown sistem (H-C3): marker SHUTDOWN harus tertulis
/// SEBELUM handler SessionEnding kembali — bukan fire-and-forget — dan
/// e.Cancel tidak boleh disentuh (Cancel=true berarti meminta shutdown
/// dibatalkan, bukan sinyal "sedang menangani").
/// </summary>
public sealed class WorkPulseWorkerShutdownTests
{
    // ---------- fakes ----------

    private sealed class StubSessionTracker : ISessionTracker
    {
        public event EventHandler<SessionChangeEventArgs>? SessionChanged;
        public void Raise(SessionChangeReason reason, int sessionId)
            => SessionChanged?.Invoke(this, SessionChangeEventArgs.Create(sessionId, reason));
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<SessionInfo>> GetActiveConsoleSessionsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<SessionInfo>>(Array.Empty<SessionInfo>());
        public Task<SessionInfo?> GetSessionAsync(int sessionId, CancellationToken cancellationToken = default)
            => Task.FromResult<SessionInfo?>(null);
        public int GetActiveConsoleSessionId() => -1;
        public nint GetUserToken(int sessionId) => nint.Zero;
        public bool IsRunning => true;
        public DateTime GetSessionTime(int sessionId) => DateTime.UtcNow;
        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class StubPipeServer : IPipeServer
    {
        public string PipeName => "WorkPulse.Agent.Test";
        public Task RunAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void EnsurePipeForSession(string sessionId, string userSid)
        {
        }

        public void RemovePipeForSession(string sessionId)
        {
        }

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class StubLauncher : IAgentLauncher
    {
        public Task<AgentProcessInfo> LaunchAgentAsync(SessionInfo sessionInfo, CancellationToken cancellationToken = default)
            => Task.FromResult(AgentProcessInfo.Create(1000, sessionInfo.SessionId, sessionInfo.UserSid, new SafeProcessHandle()));
        public Task<bool> StopAgentAsync(AgentProcessInfo processInfo, CancellationToken cancellationToken = default)
        {
            processInfo.HasExited = true;
            return Task.FromResult(true);
        }

        public bool IsProcessAlive(AgentProcessInfo processInfo) => !processInfo.HasExited;
    }

    private sealed class StubWatchdog : IAgentWatchdog
    {
        public bool IsRunning => true;
        public Task RegisterAsync(AgentProcessInfo processInfo, SessionInfo sessionInfo, Func<SessionInfo, CancellationToken, Task<AgentProcessInfo>> launchFunc, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
        public Task UnregisterAsync(int processId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CheckAndRestartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task UpdateHeartbeatAsync(string sessionId, DateTimeOffset receivedAt, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
        public DateTimeOffset? GetLastHeartbeat(int processId) => null;
        public IReadOnlyDictionary<int, AgentProcessInfo> GetTrackedProcesses()
            => new Dictionary<int, AgentProcessInfo>();
    }

    /// <summary>
    /// Writer yang menunda penulisan batch 500 ms — membuktikan handler
    /// BENAR-BENAR menunggu tulis selesai (bukan fire-and-forget).
    /// </summary>
    private sealed class SlowRecordingWriter : IJsonLStateWriter
    {
        public List<StateTransition> Transitions { get; } = new();
        public TimeSpan Delay { get; init; } = TimeSpan.FromMilliseconds(500);

        public Task WriteTransitionAsync(StateTransition transition, CancellationToken cancellationToken = default)
        {
            lock (Transitions)
            {
                Transitions.Add(transition);
            }
            return Task.CompletedTask;
        }

        public async Task WriteTransitionsAsync(IReadOnlyList<StateTransition> transitions, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Delay, cancellationToken);
            lock (Transitions)
            {
                Transitions.AddRange(transitions);
            }
        }

        public void Dispose()
        {
        }
    }

    // ---------- helpers ----------

    private static WorkPulseWorker CreateWorker(IJsonLStateWriter writer)
        => CreateWorkerWithMachine(writer, DateTimeOffset.UtcNow).Worker;

    /// <summary>
    /// Seperti <see cref="CreateWorker"/> tapi mengembalikan StateMachine-nya
    /// juga, agar tes bisa membuka interval sebelum worker di-stop.
    /// </summary>
    private static (WorkPulseWorker Worker, StateMachine Machine) CreateWorkerWithMachine(
        IJsonLStateWriter writer, DateTimeOffset start)
    {
        var clock = new FakeClock(start);
        var machine = new StateMachine(writer, clock, NullLogger<StateMachine>.Instance);
#pragma warning disable CA1416 // ShutdownEventLogFallback Windows-only; test ini hanya memakai jalur platform-agnostic.
        var fallback = new ShutdownEventLogFallback(writer, NullLogger<ShutdownEventLogFallback>.Instance);
#pragma warning restore CA1416
        // Seam OS-event: matikan SystemEvents + fallback Event Log selama
        // tes ini. Di runner Windows keduanya bisa menyela jendela 300 ms
        // (event power mengubah state machine; entri shutdown di Event Log
        // image menulis marker) dan membuat hasil tes tidak deterministik.
        // Satu-satunya tes di kelas ini yang menjalankan ExecuteAsync adalah
        // StopAsync_ClosesOpenIntervalWithoutShutdownMarker.
        var worker = new WorkPulseWorker(
            new StubSessionTracker(), new StubLauncher(), new StubWatchdog(), new StubPipeServer(),
            machine, fallback, new JsonlTailReader(),
            Options.Create(new ServiceOptions { DisableOsEventSourcesForTests = true }),
            NullLogger<WorkPulseWorker>.Instance);
        return (worker, machine);
    }

    // ---------- tests ----------

    /// <summary>
    /// H-C3: HandleSystemShutdownAsync menulis marker SHUTDOWN (state Shutdown,
    /// app SYSTEM) — bukan hanya menutup interval terakhir.
    /// </summary>
    [Fact]
    public async Task HandleSystemShutdown_WritesShutdownMarker()
    {
        var writer = new MockJsonLStateWriter();
        var worker = CreateWorker(writer);

        await worker.HandleSystemShutdownAsync();

        Assert.Contains(writer.Transitions, t => t.State == ComputerState.Shutdown && t.App == "SYSTEM");
    }

    /// <summary>
    /// H-C3 (inti race): HandleSystemShutdownAsync baru kembali SETELAH
    /// penulisan selesai — dengan writer lambat 500 ms, pemanggilan
    /// memakan waktu ≥400 ms dan marker sudah ada saat kembali. Versi
    /// fire-and-forget lama akan kembali seketika tanpa marker.
    /// </summary>
    [Fact]
    public async Task HandleSystemShutdown_WaitsForWriteBeforeReturning()
    {
        var writer = new SlowRecordingWriter();
        var worker = CreateWorker(writer);

        var stopwatch = Stopwatch.StartNew();
        await worker.HandleSystemShutdownAsync();
        stopwatch.Stop();

        Assert.True(stopwatch.Elapsed >= TimeSpan.FromMilliseconds(400),
            $"HandleSystemShutdownAsync kembali terlalu cepat ({stopwatch.ElapsedMilliseconds} ms) — penulisan belum selesai.");
        Assert.Contains(writer.Transitions, t => t.State == ComputerState.Shutdown);
    }

    /// <summary>
    /// H-C3 (jalur event lengkap): alasan SystemShutdown menulis marker
    /// SEBELUM kembali (writer lambat 500 ms). Versi fire-and-forget lama
    /// akan kembali seketika tanpa marker.
    /// Catatan: e.Cancel tidak bisa diuji lewat SessionEndingEventArgs di
    /// Linux (konstruktornya melempar PlatformNotSupportedException) —
    /// non-veto dibuktikan dari kode: tidak ada penugasan ke e.Cancel di
    /// WorkPulseWorker.cs (grep "e.Cancel" kosong).
    /// </summary>
    [Fact]
    public void HandleSessionEndReason_SystemShutdown_WritesMarkerBeforeReturning()
    {
        var writer = new SlowRecordingWriter();
        var worker = CreateWorker(writer);

        var stopwatch = Stopwatch.StartNew();
#pragma warning disable CA1416 // HandleSessionEndReason + SessionEndReasons Windows-only; test ini hanya memakai jalur platform-agnostic.
        worker.HandleSessionEndReason(SessionEndReasons.SystemShutdown);
#pragma warning restore CA1416
        stopwatch.Stop();

        Assert.True(stopwatch.Elapsed >= TimeSpan.FromMilliseconds(400),
            $"HandleSessionEndReason kembali terlalu cepat ({stopwatch.ElapsedMilliseconds} ms) — marker belum tertulis.");
        Assert.Contains(writer.Transitions, t => t.State == ComputerState.Shutdown);
    }

    /// <summary>
    /// H-C3: alasan selain SystemShutdown (mis. Logoff) tidak menulis marker.
    /// </summary>
    [Fact]
    public void HandleSessionEndReason_Logoff_DoesNotWriteMarker()
    {
        var writer = new MockJsonLStateWriter();
        var worker = CreateWorker(writer);

#pragma warning disable CA1416 // HandleSessionEndReason + SessionEndReasons Windows-only; test ini hanya memakai jalur platform-agnostic.
        worker.HandleSessionEndReason(SessionEndReasons.Logoff);
#pragma warning restore CA1416

        Assert.Empty(writer.Transitions);
    }

    /// <summary>
    /// WP-SRVC-001 (M-C1): stop Service biasa (bukan shutdown OS) menutup
    /// interval terakhir — interval ActiveApp tercatat lengkap, bukan
    /// hilang, dan TIDAK ada marker SHUTDOWN (berhenti Service bukan
    /// shutdown OS). Sebelum perbaikan, finally worker tidak pernah
    /// menutup interval.
    /// Berjalan di Linux: semua dependensi worker adalah stub/fake.
    /// </summary>
    [Fact]
    public async Task StopAsync_ClosesOpenIntervalWithoutShutdownMarker()
    {
        var writer = new MockJsonLStateWriter();
        var start = new DateTimeOffset(2026, 12, 27, 10, 0, 0, TimeSpan.FromHours(7));
        var (worker, machine) = CreateWorkerWithMachine(writer, start);

        using var cts = new CancellationTokenSource();
        await worker.StartAsync(cts.Token);
        await Task.Delay(300, CancellationToken.None);
        // Buka interval ActiveApp sesudah StartBootLoginScreen worker,
        // supaya urutannya deterministik (tidak balapan dengan startup).
        machine.ApplyAgentEvent(start.AddMinutes(2), ComputerState.ActiveApp, "chrome.exe", "Google Chrome");
        cts.Cancel();
        await worker.StopAsync(CancellationToken.None);

        // BootLoginScreen [start, +2m) + ActiveApp [+2m, stop) — lengkap.
        var last = writer.Transitions.LastOrDefault(t => t.State == ComputerState.ActiveApp);
        Assert.NotNull(last);
        Assert.Equal("chrome.exe", last.App);
        Assert.Equal(start.AddMinutes(2), last.Start);
        Assert.True(last.End > last.Start, "Interval terakhir harus tertutup dengan End > Start.");
        Assert.True(last.Dur > 0, "Durasi interval terakhir harus > 0.");
        Assert.DoesNotContain(writer.Transitions, t => t.State == ComputerState.Shutdown);
    }
}
