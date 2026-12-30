using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using WorkPulse.Core.Domain;
using WorkPulse.Core.Serialization;
using WorkPulse.Service.Agent;
using WorkPulse.Service.Configuration;
using WorkPulse.Service.IPC;
using WorkPulse.Service.Session;
using Xunit;

namespace WorkPulse.Service.Tests;

/// <summary>
/// Pengujian wiring produksi jalur heartbeat (H-C1): pesan heartbeat yang
/// masuk lewat <see cref="AgentConnectionHandler"/> yang dibuat oleh
/// <see cref="PipeServerManager"/> harus sampai ke
/// <see cref="AgentWatchdog"/> dan me-reset jam timeout-nya.
/// Sebelum perbaikan, handler memakai NullAgentHeartbeatNotifier (karena
/// SetHeartbeatNotifier tidak pernah dipanggil) dan Agent tidak pernah
/// mengirim heartbeat — IsHeartbeatTimeout() selalu false.
/// Waktu dikendalikan via TimeProvider palsu; stempel heartbeat diambil
/// dari sent_at pesan (Agent dan Service satu mesin, jamnya sama).
/// </summary>
public sealed class AgentHeartbeatWiringTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 24, 14, 0, 0, TimeSpan.Zero);

    // ---------- helpers ----------

    private sealed class FakeTimeProvider : TimeProvider
    {
        private DateTimeOffset _now;
        public FakeTimeProvider(DateTimeOffset start) => _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class FakeLauncher : IAgentLauncher
    {
        public int LaunchCount { get; private set; }
        public int NextPid { get; set; } = 1000;

        public Task<AgentProcessInfo> LaunchAgentAsync(SessionInfo sessionInfo, CancellationToken cancellationToken = default)
        {
            LaunchCount++;
            var pid = NextPid++;
            return Task.FromResult(AgentProcessInfo.Create(
                pid, sessionInfo.SessionId, sessionInfo.UserSid,
                new SafeProcessHandle()));
        }

        public Task<bool> StopAgentAsync(AgentProcessInfo processInfo, CancellationToken cancellationToken = default)
        {
            processInfo.HasExited = true;
            return Task.FromResult(true);
        }

        public bool IsProcessAlive(AgentProcessInfo processInfo) => !processInfo.HasExited;
    }

    private sealed class StubTransitionHandler : IStateTransitionHandler
    {
        public Task<ApplyAgentResult> HandleAsync(StateTransitionEvent transitionEvent, CancellationToken cancellationToken = default)
            => Task.FromResult(ApplyAgentResult.AppliedResult);
    }

    private static AgentWatchdog CreateWatchdog(FakeLauncher launcher, FakeTimeProvider time)
    {
        return new AgentWatchdog(
            Options.Create(new RestartPolicyOptions
            {
                BaseDelaySeconds = 0,
                MaxDelaySeconds = 0,
                MaxAttemptsPerHour = 5,
                CooldownAfterCapSeconds = 900
            }),
            Options.Create(new WatchdogOptions { Enabled = true }),
            Options.Create(new HeartbeatOptions { IntervalSeconds = 15, TimeoutSeconds = 45 }),
            launcher,
            NullLogger<AgentWatchdog>.Instance,
            time);
    }

    private static async Task RegisterAgentAsync(AgentWatchdog watchdog, FakeLauncher launcher)
    {
        var session = SessionInfo.Create(
            2, "S-1-5-21-test", "TEST\\dell", SessionState.Active,
            isConsole: true, DateTime.UtcNow);
        var info = AgentProcessInfo.Create(100, session.SessionId, session.UserSid, new SafeProcessHandle());
        await watchdog.RegisterAsync(info, session, (s, token) => launcher.LaunchAgentAsync(s, token));
    }

    /// <summary>
    /// Satu frame heartbeat length-prefixed untuk dimasukkan ke stream handler.
    /// </summary>
    private static MemoryStream HeartbeatFrame(string sessionId, long? sequence, DateTimeOffset sentAt)
    {
        var message = new
        {
            protocol_version = 1,
            type = "heartbeat",
            session_id = sessionId,
            monotonic_sequence = sequence,
            sent_at = sentAt
        };
        var payload = JsonSerializer.SerializeToUtf8Bytes(message, AgentProtocolJsonOptions.Options);
        var stream = new MemoryStream();
        stream.Write(BitConverter.GetBytes(payload.Length));
        stream.Write(payload);
        stream.Position = 0;
        return stream;
    }

    /// <summary>
    /// Baca respons yang ditulis handler ke stream setelah request.
    /// </summary>
    private static AgentResponse? ReadResponse(MemoryStream stream, int requestLength)
    {
        stream.Position = 4 + requestLength;
        var lengthBuffer = new byte[4];
        if (stream.Read(lengthBuffer, 0, 4) != 4)
            return null;
        var length = BitConverter.ToInt32(lengthBuffer, 0);
        var payload = new byte[length];
        if (stream.Read(payload, 0, length) != length)
            return null;
        return JsonSerializer.Deserialize<AgentResponse>(payload, AgentProtocolJsonOptions.Options);
    }

    // ---------- tests ----------

    /// <summary>
    /// Handler yang dibuat PipeServerManager memakai notifier ASLI: heartbeat
    /// yang masuk memperbarui stempel watchdog (jam timeout me-reset), jadi
    /// Agent tidak di-restart selagi heartbeat datang — dan di-restart begitu
    /// heartbeat berhenti 45 detik.
    /// </summary>
    [Fact]
    public async Task ManagerHandler_Heartbeat_UpdatesWatchdogTimestamp()
    {
        var time = new FakeTimeProvider(Start);
        var launcher = new FakeLauncher();
        var watchdog = CreateWatchdog(launcher, time);
        await RegisterAgentAsync(watchdog, launcher);

        using var loggerFactory = LoggerFactory.Create(builder => { });
#pragma warning disable CA1416 // PipeServerManager Windows-only; test ini hanya memakai wiring handler-nya (tanpa API Windows).
        var manager = new PipeServerManager(
            Options.Create(new ServiceOptions()),
            loggerFactory,
            new StubTransitionHandler(),
            new MonotonicSequenceValidator(NullLogger<MonotonicSequenceValidator>.Instance),
            watchdog);
        var handler = manager.CreateConnectionHandler();
#pragma warning restore CA1416

        // Heartbeat dikirim Agent pada Start+30 detik.
        using var stream = HeartbeatFrame("2", 1, Start.AddSeconds(30));
        var requestLength = (int)stream.Length - 4;
        await handler.RunAsync(stream, "2", CancellationToken.None);

        // Pada Start+60 (30 detik setelah heartbeat) belum ada restart...
        time.Advance(TimeSpan.FromSeconds(60));
        await watchdog.CheckAndRestartAsync();
        Assert.Equal(0, launcher.LaunchCount);

        // ...tapi pada Start+76 (46 detik setelah heartbeat terakhir) restart.
        time.Advance(TimeSpan.FromSeconds(16));
        await watchdog.CheckAndRestartAsync();
        Assert.Equal(1, launcher.LaunchCount);
    }

    /// <summary>
    /// Kontrol regresi: handler TANPA SetHeartbeatNotifier (jalur lama yang
    /// mati) tetap menjawab heartbeat_ack, tapi watchdog tidak pernah
    /// diperbarui — Agent di-restart hanya karena benih registrasi timeout,
    /// padahal heartbeat baru saja datang.
    /// </summary>
    [Fact]
    public async Task HandlerWithoutNotifier_HeartbeatAckedButWatchdogNotUpdated()
    {
        var time = new FakeTimeProvider(Start);
        var launcher = new FakeLauncher();
        var watchdog = CreateWatchdog(launcher, time);
        await RegisterAgentAsync(watchdog, launcher);

        var handler = new AgentConnectionHandler(
            new StubTransitionHandler(),
            NullLogger<AgentConnectionHandler>.Instance,
            new MonotonicSequenceValidator(NullLogger<MonotonicSequenceValidator>.Instance));

        using var stream = HeartbeatFrame("2", 1, Start.AddSeconds(30));
        var requestLength = (int)stream.Length - 4;
        await handler.RunAsync(stream, "2", CancellationToken.None);

        var response = ReadResponse(stream, requestLength);
        Assert.NotNull(response);
        Assert.True(response.Accepted);
        Assert.Equal("heartbeat_ack", response.Type);

        // Pada Start+60 heartbeat "terbaru" berumur 30 detik bila wiring hidup;
        // dengan notifier Null, yang dipegang watchdog hanyalah benih
        // registrasi (umur 60 detik) → restart terjadi.
        time.Advance(TimeSpan.FromSeconds(60));
        await watchdog.CheckAndRestartAsync();
        Assert.Equal(1, launcher.LaunchCount);
    }

    /// <summary>
    /// Heartbeat dengan sequence tidak valid ditolak dan TIDAK memperbarui
    /// stempel watchdog.
    /// </summary>
    [Fact]
    public async Task ManagerHandler_InvalidSequenceHeartbeat_DoesNotUpdateWatchdog()
    {
        var time = new FakeTimeProvider(Start);
        var launcher = new FakeLauncher();
        var watchdog = CreateWatchdog(launcher, time);
        await RegisterAgentAsync(watchdog, launcher);

        using var loggerFactory = LoggerFactory.Create(builder => { });
#pragma warning disable CA1416 // PipeServerManager Windows-only; test ini hanya memakai wiring handler-nya (tanpa API Windows).
        var manager = new PipeServerManager(
            Options.Create(new ServiceOptions()),
            loggerFactory,
            new StubTransitionHandler(),
            new MonotonicSequenceValidator(NullLogger<MonotonicSequenceValidator>.Instance),
            watchdog);
        var handler = manager.CreateConnectionHandler();
#pragma warning restore CA1416

        using var stream = HeartbeatFrame("2", null, Start.AddSeconds(30));
        var requestLength = (int)stream.Length - 4;
        await handler.RunAsync(stream, "2", CancellationToken.None);

        var response = ReadResponse(stream, requestLength);
        Assert.NotNull(response);
        Assert.False(response.Accepted);
        Assert.Equal("invalid_sequence", response.ErrorCode);

        time.Advance(TimeSpan.FromSeconds(60));
        await watchdog.CheckAndRestartAsync();
        Assert.Equal(1, launcher.LaunchCount);
    }
}
