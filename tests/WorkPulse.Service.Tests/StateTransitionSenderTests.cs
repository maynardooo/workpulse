using System.IO.Pipes;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using WorkPulse.Agent.Ipc;
using WorkPulse.Core.Domain;
using WorkPulse.Core.Serialization;
using WorkPulse.Service.Configuration;
using WorkPulse.Service.IPC;
using Xunit;

namespace WorkPulse.Service.Tests;

/// <summary>
/// Pengujian kelas ASLI <see cref="StateTransitionSender"/> (H-T1), termasuk
/// <see cref="StateTransitionSender.SendHeartbeatAsync"/> baru dari H-C1.
/// Pengiriman berjalan lewat pipe bernama .NET ASLI di kedua ujungnya
/// (NamedPipeServerStream + NamedPipeClientStream — terbukti bisa terhubung
/// di viculus/Linux lewat probe); yang di-fake hanyalah logika sisi server
/// (FakeProtocolServer berbicara protokol yang sama: framing length-prefixed
/// + JSON snake_case), plus satu tes interop dengan handler ASLI
/// (<see cref="AgentConnectionHandler"/> + <see cref="AgentPipeServer"/>).
///
/// Ctor publik sender melempar di luar Windows, jadi tes memakai ctor
/// internal khusus tes (pipe sudah terhubung); perilaku produksi tidak
/// berubah — ctor itu hanya melewati guard + pembuatan pipe.
/// </summary>
public sealed class StateTransitionSenderTests
{
    // StateTransitionSender + AgentPipeServer dianotasi Windows-only; tes ini
    // memakai pipe .NET asli yang juga jalan di Linux.
#pragma warning disable CA1416

    // ---------- fake protocol server (sisi Service yang setia) ----------

    private sealed record ReceivedMessage(string Type, string SessionId, long? Sequence, string? State, string? App, string? Title)
    {
        public static ReceivedMessage Parse(byte[] frame)
        {
            using var doc = JsonDocument.Parse(frame);
            var root = doc.RootElement;
            string? state = null, app = null, title = null;
            if (root.TryGetProperty("transition_event", out var te))
            {
                state = te.GetProperty("state").GetString();
                app = te.GetProperty("app").GetString();
                title = te.GetProperty("title").GetString();
            }
            return new ReceivedMessage(
                root.GetProperty("type").GetString() ?? "",
                root.GetProperty("session_id").GetString() ?? "",
                root.TryGetProperty("monotonic_sequence", out var seq) && seq.ValueKind != JsonValueKind.Null
                    ? seq.GetInt64()
                    : null,
                state, app, title);
        }
    }

    /// <summary>
    /// Server pipe bernama yang berbicara protokol Agent → Service persis
    /// seperti handler asli: baca frame length-prefixed, catat pesannya,
    /// jawab welcome/ack/heartbeat_ack (atau jawaban kustom dari Responder).
    /// Satu-satunya yang tidak nyata adalah KEPUTUSAN jawabannya — transport
    /// dan framing-nya pipe .NET asli.
    /// </summary>
    private sealed class FakeProtocolServer : IAsyncDisposable
    {
        /// <summary>Marker: tutup koneksi tanpa menjawab (uji EOF di sender).</summary>
        public static readonly object NoResponse = new();

        public string PipeName { get; } = "WorkPulse.Test." + Guid.NewGuid().ToString("N");

        /// <summary>
        /// Jawaban kustom per pesan; null = jawaban default. Mengembalikan
        /// <see cref="NoResponse"/> = tutup koneksi tanpa menjawab.
        /// </summary>
        public Func<ReceivedMessage, object?>? Responder { get; set; }

        private readonly CancellationTokenSource _cts = new();
        private readonly List<ReceivedMessage> _received = new();
        private readonly object _receivedLock = new();
        private Task? _acceptLoop;

        public IReadOnlyList<ReceivedMessage> Received
        {
            get { lock (_receivedLock) return _received.ToList(); }
        }

        public void Start() => _acceptLoop = AcceptLoopAsync(_cts.Token);

        public static object ErrorResponse(string sessionId, string errorCode, string errorMessage)
            => Response("error", sessionId, accepted: false, errorCode, errorMessage);

        private static object Response(string type, string sessionId, bool accepted, string? errorCode = null, string? errorMessage = null)
            => new
            {
                protocol_version = 1,
                type,
                session_id = sessionId,
                accepted,
                error_code = errorCode,
                error_message = errorMessage
            };

        private static object DefaultResponse(ReceivedMessage msg) => msg.Type switch
        {
            "hello" => Response("welcome", msg.SessionId, accepted: true),
            "state_transition" => Response("ack", msg.SessionId, accepted: true),
            "heartbeat" => Response("heartbeat_ack", msg.SessionId, accepted: true),
            _ => Response("error", msg.SessionId, accepted: false, "invalid_message", "Tipe pesan tidak didukung.")
        };

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                var stream = new NamedPipeServerStream(PipeName, PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                try
                {
                    await stream.WaitForConnectionAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    await stream.DisposeAsync();
                    break;
                }
                catch
                {
                    await stream.DisposeAsync();
                    continue;
                }

                _ = HandleConnectionAsync(stream, ct);
            }
        }

        private async Task HandleConnectionAsync(NamedPipeServerStream stream, CancellationToken ct)
        {
            await using (stream)
            {
                try
                {
                    while (!ct.IsCancellationRequested)
                    {
                        // Framing sisi Service (publik) — format kabelnya sama
                        // dengan framing internal sisi Agent.
                        var frame = await WorkPulse.Service.IPC.LengthPrefixedFraming.ReadAsync(stream, ct);
                        if (frame is null) return;
                        var received = ReceivedMessage.Parse(frame);
                        lock (_receivedLock) _received.Add(received);

                        var response = Responder?.Invoke(received) ?? DefaultResponse(received);
                        if (ReferenceEquals(response, NoResponse)) return;

                        var payload = JsonSerializer.SerializeToUtf8Bytes(response, AgentProtocolJsonOptions.Options);
                        await WorkPulse.Service.IPC.LengthPrefixedFraming.WriteAsync(stream, payload, ct);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                }
                catch
                {
                    // Klien pergi / stream rusak — akhiri koneksi ini.
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            if (_acceptLoop is not null)
            {
                try { await _acceptLoop; } catch (OperationCanceledException) { }
            }
            _cts.Dispose();
        }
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

    private sealed class RecordingNotifier : IAgentHeartbeatNotifier
    {
        private readonly object _lock = new();
        public List<(string SessionId, long Sequence, DateTimeOffset? SentAt)> Calls { get; } = new();

        public Task NotifyHeartbeat(string sessionId, long sequence, DateTimeOffset? sentAt)
        {
            lock (_lock) Calls.Add((sessionId, sequence, sentAt));
            return Task.CompletedTask;
        }
    }

    // ---------- helpers ----------

    private static StateTransitionEvent TestEvent() => new()
    {
        Timestamp = new DateTimeOffset(2026, 12, 26, 23, 0, 0, TimeSpan.Zero),
        State = ComputerState.ActiveApp,
        App = "chrome.exe",
        Title = "Test"
    };

    /// <summary>
    /// Sender yang sudah terhubung ke FakeProtocolServer lewat pipe bernama
    /// .NET asli, beserta servernya — dibuang bersamaan (sender dulu,
    /// lalu server). Server sudah mendengarkan sebelum klien connect.
    /// </summary>
    private sealed class ConnectedSender : IAsyncDisposable
    {
        public required StateTransitionSender Sender { get; init; }
        public required FakeProtocolServer Server { get; init; }

        public async ValueTask DisposeAsync()
        {
            await Sender.DisposeAsync();
            await Server.DisposeAsync();
        }
    }

    private static async Task<ConnectedSender> CreateConnectedSenderAsync(int sessionId = 2)
    {
        var server = new FakeProtocolServer();
        server.Start();
        var client = new NamedPipeClientStream(".", server.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        using var connectCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await client.ConnectAsync(connectCts.Token);
        var sender = new StateTransitionSender(client, sessionId, server.PipeName);
        return new ConnectedSender { Sender = sender, Server = server };
    }

    // ---------- tests ----------

    [Fact]
    public void PublicConstructor_ThrowsPlatformNotSupported_OnNonWindows()
    {
        if (OperatingSystem.IsWindows())
            return; // Di Windows ctor publik memang jalan (dipakai Agent).
        Assert.Throws<PlatformNotSupportedException>(() => new StateTransitionSender("WorkPulse.Agent.2"));
    }

    [Fact]
    public async Task SendStateTransitionAsync_DeliversEventOverRealNamedPipe()
    {
        await using var connected = await CreateConnectedSenderAsync();
        var sender = connected.Sender;
        var server = connected.Server;

        var result = await sender.SendStateTransitionAsync(TestEvent());

        Assert.True(result.Success);
        var received = Assert.Single(server.Received);
        Assert.Equal("state_transition", received.Type);
        Assert.Equal("2", received.SessionId);
        Assert.Equal(1, received.Sequence);
        Assert.Equal("active_app", received.State);
        Assert.Equal("chrome.exe", received.App);
        Assert.Equal("Test", received.Title);
        Assert.True(sender.IsConnected);
    }

    /// <summary>
    /// state_transition dan heartbeat berbagi SATU counter monotonik
    /// (dokumen H-C1): transisi pertama seq 1, heartbeat berikutnya seq 2.
    /// </summary>
    [Fact]
    public async Task SendHeartbeatAsync_AfterTransition_SharesMonotonicCounter()
    {
        await using var connected = await CreateConnectedSenderAsync();
        var sender = connected.Sender;
        var server = connected.Server;

        var transition = await sender.SendStateTransitionAsync(TestEvent());
        var heartbeat = await sender.SendHeartbeatAsync();

        Assert.True(transition.Success);
        Assert.True(heartbeat);
        Assert.Equal(2, server.Received.Count);
        Assert.Equal("state_transition", server.Received[0].Type);
        Assert.Equal(1, server.Received[0].Sequence);
        Assert.Equal("heartbeat", server.Received[1].Type);
        Assert.Equal(2, server.Received[1].Sequence);
    }

    [Fact]
    public async Task SendHeartbeatAsync_WhenNotConnected_ReturnsFalse()
    {
        var client = new NamedPipeClientStream(".", "WorkPulse.Test.NoListener." + Guid.NewGuid().ToString("N"),
            PipeDirection.InOut, PipeOptions.Asynchronous);
        await using var sender = new StateTransitionSender(client, 2, "unused");

        Assert.False(sender.IsConnected);
        Assert.False(await sender.SendHeartbeatAsync());
    }

    [Fact]
    public async Task SendStateTransitionAsync_NotConnectedWithCancelledToken_ReturnsFailure()
    {
        var client = new NamedPipeClientStream(".", "WorkPulse.Test.NoListener." + Guid.NewGuid().ToString("N"),
            PipeDirection.InOut, PipeOptions.Asynchronous);
        await using var sender = new StateTransitionSender(client, 2, "unused");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var result = await sender.SendStateTransitionAsync(TestEvent(), cts.Token);

        Assert.False(result.Success);
        Assert.NotNull(result.ErrorMessage);
    }

    [Fact]
    public async Task SendStateTransitionAsync_ServerClosesWithoutResponse_ReturnsFailure()
    {
        await using var connected = await CreateConnectedSenderAsync();
        var sender = connected.Sender;
        var server = connected.Server;
        server.Responder = _ => FakeProtocolServer.NoResponse;

        var result = await sender.SendStateTransitionAsync(TestEvent());

        Assert.False(result.Success);
        Assert.False(result.IsInvalidSequence);
        Assert.False(result.IsExplicitlyRejected);
    }

    /// <summary>
    /// Penolakan eksplisit (ignored_locked): sender melapor
    /// IsExplicitlyRejected dan TETAP terhubung — hanya invalid_sequence
    /// yang memutus koneksi.
    /// </summary>
    [Fact]
    public async Task SendStateTransitionAsync_ExplicitRejection_ReturnsIsExplicitlyRejected_AndStaysConnected()
    {
        await using var connected = await CreateConnectedSenderAsync();
        var sender = connected.Sender;
        var server = connected.Server;
        server.Responder = msg => msg.Type == "state_transition"
            ? FakeProtocolServer.ErrorResponse(msg.SessionId, "ignored_locked", "session_locked")
            : null;

        var result = await sender.SendStateTransitionAsync(TestEvent());

        Assert.False(result.Success);
        Assert.True(result.IsExplicitlyRejected);
        Assert.False(result.IsInvalidSequence);
        Assert.True(sender.IsConnected);
        Assert.True(await sender.SendHeartbeatAsync());
    }

    /// <summary>
    /// invalid_sequence: sender me-reset counter ke 0 dan memutuskan pipe;
    /// setelah ConnectAsync ulang (hello), pengiriman jalan lagi dan
    /// sequence mulai lagi dari 1 — bukan melanjutkan angka lama.
    /// </summary>
    [Fact]
    public async Task SendStateTransitionAsync_InvalidSequence_ResetsCounterAndDisconnects_ThenReconnects()
    {
        await using var connected = await CreateConnectedSenderAsync();
        var sender = connected.Sender;
        var server = connected.Server;
        var rejectionsLeft = 1;
        server.Responder = msg =>
        {
            if (msg.Type == "state_transition" && Interlocked.Decrement(ref rejectionsLeft) >= 0)
                return FakeProtocolServer.ErrorResponse(msg.SessionId, "invalid_sequence", "monotonic_sequence melanggar urutan.");
            return null;
        };

        var rejected = await sender.SendStateTransitionAsync(TestEvent());
        Assert.False(rejected.Success);
        Assert.True(rejected.IsInvalidSequence);
        Assert.False(sender.IsConnected);

        using var reconnectCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await sender.ConnectAsync(reconnectCts.Token);
        Assert.True(sender.IsConnected);

        var retried = await sender.SendStateTransitionAsync(TestEvent());
        Assert.True(retried.Success);
        var heartbeat = await sender.SendHeartbeatAsync();
        Assert.True(heartbeat);

        // Urutan sequence yang DITERIMA server: 1 (ditolak), lalu 1 lagi
        // (sesudah reset) dan 2 — membuktikan counter di-reset ke 0,
        // bukan melanjutkan ke 2 dan 3.
        var sequences = server.Received
            .Where(m => m.Type is "state_transition" or "heartbeat")
            .Select(m => m.Sequence)
            .ToList();
        Assert.Equal(new long?[] { 1, 1, 2 }, sequences);
    }

    /// <summary>
    /// Interop dengan handler ASLI lewat pipe server ASLI: transisi yang
    /// sequence-nya ditolak validator asli (pre-seed 10) dijawab
    /// invalid_sequence; sesudah reconnect, hello me-reset validator dan
    /// transisi + heartbeat diterima — heartbeat sampai ke notifier dengan
    /// sequence yang benar.
    /// </summary>
    [Fact]
    public async Task SendStateTransitionAsync_WithRealHandler_InteropsEndToEnd()
    {
        var pipeName = "WorkPulse.Test." + Guid.NewGuid().ToString("N");
        var stubHandler = new StubTransitionHandler();
        var notifier = new RecordingNotifier();
        var validator = new MonotonicSequenceValidator(NullLogger<MonotonicSequenceValidator>.Instance);
        var handler = new AgentConnectionHandler(
            stubHandler,
            NullLogger<AgentConnectionHandler>.Instance,
            validator);
        handler.SetHeartbeatNotifier(notifier);

        var pipeServer = new AgentPipeServer(
            pipeName,
            Options.Create(new ServiceOptions()),
            NullLogger<AgentPipeServer>.Instance,
            "S-1-5-21-1000-1000-1000-1000",
            (stream, ct) => handler.RunAsync(stream, "2", ct));
        try
        {
            await pipeServer.RunAsync();
            var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            using (var connectCts = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
            {
                await client.ConnectAsync(connectCts.Token);
            }
            await using var sender = new StateTransitionSender(client, 2, pipeName);

            // Validator sudah di 10: sequence 1 dari sender ditolak.
            Assert.True(validator.TryValidate("2", 10, out _));
            var rejected = await sender.SendStateTransitionAsync(TestEvent());
            Assert.False(rejected.Success);
            Assert.True(rejected.IsInvalidSequence);
            Assert.Empty(stubHandler.Received);
            Assert.False(sender.IsConnected);

            // Reconnect: hello me-reset validator di handler.
            using var reconnectCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await sender.ConnectAsync(reconnectCts.Token);
            var retried = await sender.SendStateTransitionAsync(TestEvent());
            Assert.True(retried.Success);
            var received = Assert.Single(stubHandler.Received);
            Assert.Equal(ComputerState.ActiveApp, received.State);
            Assert.Equal("chrome.exe", received.App);

            var heartbeat = await sender.SendHeartbeatAsync();
            Assert.True(heartbeat);
            var call = Assert.Single(notifier.Calls);
            Assert.Equal("2", call.SessionId);
            Assert.Equal(2, call.Sequence);
        }
        finally
        {
            pipeServer.Dispose();
        }
    }

#pragma warning restore CA1416
}
