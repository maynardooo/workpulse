using System.IO.Pipes;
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
/// Pengujian kelas ASLI <see cref="PipeServerManager"/> (H-T1): validasi SID,
/// pembuatan/penghapusan pipe per sesi, dan end-to-end pipe bernama .NET asli
/// (hello → heartbeat → state_transition) dengan notifier heartbeat ASLI
/// yang meneruskan ke watchdog.
///
/// Wiring notifier itu sendiri (handler yang dibuat manager harus memakai
/// AgentHeartbeatNotifier, bukan Null) juga ditutup
/// AgentHeartbeatWiringTests; di sini dibuktikan lewat pipe yang dibuat
/// manager — bukan handler yang dirakit manual.
/// </summary>
public sealed class PipeServerManagerTests : IDisposable
{
    private const string ValidSid = "S-1-5-21-1000-1000-1000-1000";

    // LoggerFactory hidup selama satu tes (manager memakainya secara malas
    // saat membuat pipe); dibuang setelah tes selesai.
    private readonly ILoggerFactory _loggerFactory = LoggerFactory.Create(builder => { });

    public void Dispose() => _loggerFactory.Dispose();

    // PipeServerManager dianotasi Windows-only; tes ini hanya memakai jalur
    // platform-agnostic-nya (validasi SID murni + NamedPipeServerStream
    // biasa di Linux; ACL Windows tidak dipakai di sini).
#pragma warning disable CA1416

    // ---------- fakes ----------

    private sealed class RecordingWatchdog : IAgentWatchdog
    {
        private readonly object _lock = new();
        public List<(string SessionId, DateTimeOffset ReceivedAt)> Heartbeats { get; } = new();
        public bool IsRunning => true;

        public Task RegisterAsync(AgentProcessInfo processInfo, SessionInfo sessionInfo, Func<SessionInfo, CancellationToken, Task<AgentProcessInfo>> launchFunc, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task UnregisterAsync(int processId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task CheckAndRestartAsync(CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task UpdateHeartbeatAsync(string sessionId, DateTimeOffset receivedAt, CancellationToken cancellationToken = default)
        {
            lock (_lock) Heartbeats.Add((sessionId, receivedAt));
            return Task.CompletedTask;
        }

        public DateTimeOffset? GetLastHeartbeat(int processId) => null;

        public IReadOnlyDictionary<int, AgentProcessInfo> GetTrackedProcesses()
            => new Dictionary<int, AgentProcessInfo>();
    }

    private sealed class StubTransitionHandler : IStateTransitionHandler
    {
        private readonly object _lock = new();
        public List<StateTransitionEvent> Received { get; } = new();

        public Task<ApplyAgentResult> HandleAsync(StateTransitionEvent transitionEvent, CancellationToken cancellationToken = default)
        {
            lock (_lock) Received.Add(transitionEvent);
            return Task.FromResult(ApplyAgentResult.AppliedResult);
        }
    }

    // ---------- helpers ----------

    private PipeServerManager CreateManager(IAgentWatchdog watchdog, IStateTransitionHandler? handler = null)
    {
        return new PipeServerManager(
            Options.Create(new ServiceOptions()),
            _loggerFactory,
            handler ?? new StubTransitionHandler(),
            new MonotonicSequenceValidator(NullLogger<MonotonicSequenceValidator>.Instance),
            watchdog);
    }

    /// <summary>
    /// Satu frame length-prefixed (4 byte little-endian + JSON snake_case).
    /// </summary>
    private static byte[] Frame(object message)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(message, AgentProtocolJsonOptions.Options);
        var frame = new byte[4 + payload.Length];
        BitConverter.GetBytes(payload.Length).CopyTo(frame, 0);
        payload.CopyTo(frame, 4);
        return frame;
    }

    private static async Task<AgentResponse?> ReadResponseAsync(Stream stream, CancellationToken ct)
    {
        var frame = await LengthPrefixedFraming.ReadAsync(stream, ct);
        return frame is null ? null : JsonSerializer.Deserialize<AgentResponse>(frame, AgentProtocolJsonOptions.Options);
    }

    private static async Task<NamedPipeClientStream> ConnectAsync(string pipeName, int timeoutMs = 30000)
    {
        var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        using var cts = new CancellationTokenSource(timeoutMs);
        await client.ConnectAsync(cts.Token);
        return client;
    }

    /// <summary>
    /// Membuktikan tidak ada pipe yang mendengarkan nama itu: connect harus
    /// gagal (Timeout bila tidak ada listener; IOException bila socket
    /// ditutup saat connect). Di-poll berbasis waktu (maks 30 detik)
    /// karena Dispose server membatalkan accept loop secara asinkron —
    /// sesaat setelah Remove/Dispose, satu connect masih bisa lolos
    /// lewat celah itu. Jumlah percobaan tetap bisa habis sebelum
    /// Dispose selesai di runner yang lambat (flaky); batas waktu tidak.
    /// </summary>
    private static async Task AssertNoPipeListeningAsync(string pipeName)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            NamedPipeClientStream? client = null;
            try
            {
                client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                using var cts = new CancellationTokenSource(300);
                await client.ConnectAsync(cts.Token);
                // Masih ada listener (celah Dispose) — buang dan coba lagi.
                client.Dispose();
                client = null;
                await Task.Delay(100);
            }
            catch (Exception ex) when (ex is TimeoutException or IOException or OperationCanceledException)
            {
                return;
            }
            finally
            {
                client?.Dispose();
            }
        }

        Assert.Fail($"Pipe {pipeName} masih menerima koneksi setelah dihapus.");
    }

    // ---------- IsValidUserSid / IsWellFormedSidString ----------

    [Theory]
    [InlineData("S-1-5-21-1000-1000-1000-1000")]
    [InlineData("S-1-5-18")]
    [InlineData("S-1-5-32-544")]
    [InlineData("S-1-5-21-2052957248-3151081838-3901093504-1001")]
    public void IsValidUserSid_ValidSids_ReturnsTrue(string sid)
    {
        Assert.True(PipeServerManager.IsValidUserSid(sid));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("UNKNOWN-TEST\\dell")]
    [InlineData("not-a-sid")]
    [InlineData("S-1-5")]
    [InlineData("S-1-5-21-abc")]
    [InlineData("S-1-5-21-")]
    [InlineData("S-1-x-1")]
    public void IsValidUserSid_InvalidSids_ReturnsFalse(string sid)
    {
        Assert.False(PipeServerManager.IsValidUserSid(sid));
    }

    [Theory]
    [InlineData("S-1-5-21-1000-1000-1000-1000", true)]
    [InlineData("S-1-5-18", true)]
    [InlineData("S-1-5", false)]
    [InlineData("S-1-5-21-abc", false)]
    [InlineData("S-1-5-21-", false)]
    [InlineData("", false)]
    [InlineData("S-1-5-21-1000-1000-1000-1000-", false)]
    public void IsWellFormedSidString_ChecksSidFormat(string sid, bool expected)
    {
        Assert.Equal(expected, PipeServerManager.IsWellFormedSidString(sid));
    }

    // ---------- ctor / argumen ----------

    [Fact]
    public void Constructor_NullArguments_Throw()
    {
        var validator = new MonotonicSequenceValidator(NullLogger<MonotonicSequenceValidator>.Instance);
        var watchdog = new RecordingWatchdog();

        Assert.Throws<ArgumentNullException>(() => new PipeServerManager(null!, _loggerFactory, new StubTransitionHandler(), validator, watchdog));
        Assert.Throws<ArgumentNullException>(() => new PipeServerManager(Options.Create(new ServiceOptions()), null!, new StubTransitionHandler(), validator, watchdog));
        Assert.Throws<ArgumentNullException>(() => new PipeServerManager(Options.Create(new ServiceOptions()), _loggerFactory, null!, validator, watchdog));
        Assert.Throws<ArgumentNullException>(() => new PipeServerManager(Options.Create(new ServiceOptions()), _loggerFactory, new StubTransitionHandler(), null!, watchdog));
        Assert.Throws<ArgumentNullException>(() => new PipeServerManager(Options.Create(new ServiceOptions()), _loggerFactory, new StubTransitionHandler(), validator, null!));
    }

    [Fact]
    public void EnsurePipeForSession_InvalidArguments_Throw()
    {
        var manager = CreateManager(new RecordingWatchdog());
        try
        {
            Assert.Throws<ArgumentException>(() => manager.EnsurePipeForSession("", ValidSid));
            Assert.Throws<ArgumentException>(() => manager.EnsurePipeForSession("   ", ValidSid));
            Assert.Throws<ArgumentException>(() => manager.EnsurePipeForSession("9101", ""));
            Assert.Throws<ArgumentException>(() => manager.EnsurePipeForSession("9101", "   "));
        }
        finally
        {
            manager.Dispose();
        }
    }

    [Fact]
    public void RemovePipeForSession_InvalidArguments_Throw()
    {
        var manager = CreateManager(new RecordingWatchdog());
        try
        {
            Assert.Throws<ArgumentException>(() => manager.RemovePipeForSession(""));
        }
        finally
        {
            manager.Dispose();
        }
    }

    // ---------- pipe per sesi ----------

    [Fact]
    public async Task EnsurePipeForSession_InvalidSid_DoesNotCreatePipe()
    {
        var manager = CreateManager(new RecordingWatchdog());
        try
        {
            manager.EnsurePipeForSession("9106", "not-a-sid");

            await AssertNoPipeListeningAsync("WorkPulse.Agent.9106");
        }
        finally
        {
            manager.Dispose();
        }
    }

    [Fact]
    public async Task EnsurePipeForSession_Twice_IsIdempotent()
    {
        var manager = CreateManager(new RecordingWatchdog());
        try
        {
            manager.EnsurePipeForSession("9102", ValidSid);
            manager.EnsurePipeForSession("9102", ValidSid);

            using var client = await ConnectAsync("WorkPulse.Agent.9102");
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await client.WriteAsync(Frame(new
            {
                protocol_version = 1,
                type = "hello",
                session_id = "9102",
                monotonic_sequence = (long?)null,
                sent_at = DateTimeOffset.UtcNow
            }), cts.Token);
            await client.FlushAsync(cts.Token);

            var response = await ReadResponseAsync(client, cts.Token);
            Assert.NotNull(response);
            Assert.True(response.Accepted);
            Assert.Equal("welcome", response.Type);
        }
        finally
        {
            manager.Dispose();
        }
    }

    /// <summary>
    /// End-to-end lewat pipe yang dibuat manager: hello → welcome, heartbeat
    /// → heartbeat_ack + watchdog dicatat (notifier ASLI dari ctor manager),
    /// state_transition → ack + event sampai ke handler.
    /// </summary>
    [Fact]
    public async Task EnsurePipeForSession_ValidSid_FullConversationOverRealPipe()
    {
        var watchdog = new RecordingWatchdog();
        var handler = new StubTransitionHandler();
        var manager = CreateManager(watchdog, handler);
        try
        {
            manager.EnsurePipeForSession("9101", ValidSid);

            using var client = await ConnectAsync("WorkPulse.Agent.9101");
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

            await client.WriteAsync(Frame(new
            {
                protocol_version = 1,
                type = "hello",
                session_id = "9101",
                monotonic_sequence = (long?)null,
                sent_at = DateTimeOffset.UtcNow
            }), cts.Token);
            await client.FlushAsync(cts.Token);
            var hello = await ReadResponseAsync(client, cts.Token);
            Assert.NotNull(hello);
            Assert.True(hello.Accepted);
            Assert.Equal("welcome", hello.Type);

            var heartbeatAt = new DateTimeOffset(2026, 12, 26, 23, 0, 0, TimeSpan.Zero);
            await client.WriteAsync(Frame(new
            {
                protocol_version = 1,
                type = "heartbeat",
                session_id = "9101",
                monotonic_sequence = 1L,
                sent_at = heartbeatAt
            }), cts.Token);
            await client.FlushAsync(cts.Token);
            var heartbeatAck = await ReadResponseAsync(client, cts.Token);
            Assert.NotNull(heartbeatAck);
            Assert.True(heartbeatAck.Accepted);
            Assert.Equal("heartbeat_ack", heartbeatAck.Type);
            Assert.Single(watchdog.Heartbeats);
            Assert.Equal("9101", watchdog.Heartbeats[0].SessionId);
            Assert.Equal(heartbeatAt, watchdog.Heartbeats[0].ReceivedAt);

            await client.WriteAsync(Frame(new
            {
                protocol_version = 1,
                type = "state_transition",
                session_id = "9101",
                transition_event = new
                {
                    timestamp = new DateTimeOffset(2026, 12, 26, 23, 0, 1, TimeSpan.Zero),
                    state = ComputerState.ActiveApp,
                    app = "chrome.exe",
                    title = "Test"
                },
                monotonic_sequence = 2L,
                sent_at = DateTimeOffset.UtcNow
            }), cts.Token);
            await client.FlushAsync(cts.Token);
            var ack = await ReadResponseAsync(client, cts.Token);
            Assert.NotNull(ack);
            Assert.True(ack.Accepted);
            Assert.Equal("ack", ack.Type);
            Assert.Single(handler.Received);
            Assert.Equal(ComputerState.ActiveApp, handler.Received[0].State);
            Assert.Equal("chrome.exe", handler.Received[0].App);
            Assert.Equal("Test", handler.Received[0].Title);
        }
        finally
        {
            manager.Dispose();
        }
    }

    [Fact]
    public async Task RemovePipeForSession_RemovesPipe()
    {
        var manager = CreateManager(new RecordingWatchdog());
        try
        {
            manager.EnsurePipeForSession("9103", ValidSid);
            using (var client = await ConnectAsync("WorkPulse.Agent.9103"))
            {
                Assert.True(client.IsConnected);
            }

            manager.RemovePipeForSession("9103");

            await AssertNoPipeListeningAsync("WorkPulse.Agent.9103");
        }
        finally
        {
            manager.Dispose();
        }
    }

    [Fact]
    public async Task Dispose_IsIdempotent_AndMethodsAfterDisposeThrow()
    {
        var manager = CreateManager(new RecordingWatchdog());

        manager.Dispose();
        manager.Dispose();

        Assert.Throws<ObjectDisposedException>(() => manager.EnsurePipeForSession("9104", ValidSid));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => manager.RunAsync());
    }

#pragma warning restore CA1416
}
