using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Text.Json;
using WorkPulse.Core.Domain;
using WorkPulse.Core.Serialization;

namespace WorkPulse.Agent.Ipc;

/// <summary>
/// Klien Named Pipe dari WorkPulse Agent ke Windows Service.
/// Mengirim <c>hello</c> handshake dan <c>state_transition</c> lewat pipe
/// <c>WorkPulse.Agent.{SessionId}</c> dengan framing length-prefixed yang sama
/// seperti sisi Service.
///
/// Fitur:
/// - Retry dengan backoff eksponensial saat Service belum siap / pipe belum ada.
/// - Reconnect otomatis saat pipe putus (Service restart), tanpa crash Agent.
/// - Monotonic sequence per pengiriman (state_transition dan heartbeat
///   berbagi satu counter agar urutan per sesi tetap monotonik).
/// - Semua kegagalan di-log dan ditangkap internal; tidak melempar exception ke luar
///   agar Agent tidak crash saat Service tidak tersedia.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class StateTransitionSender : IAsyncDisposable, IHeartbeatSender
{
    private readonly string _pipeName;
    private readonly int _sessionId;
    private readonly Action<string>? _log;
    private long _sequence;

    private NamedPipeClientStream? _pipe;
    private readonly object _pipeLock = new();
    private bool _disposed;

    /// <summary>
    /// Menggunakan opsi yang didefinisikan di WorkPulse.Core.Serialization.AgentProtocolJsonOptions
    /// sebagai satu sumber kebenaran untuk serialisasi JSON.
    /// </summary>
    private static readonly JsonSerializerOptions _jsonOptions = AgentProtocolJsonOptions.Options;

    public StateTransitionSender(string pipeName, Action<string>? log = null)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("StateTransitionSender hanya berjalan di Windows.");

        _sessionId = Process.GetCurrentProcess().SessionId;
        _pipeName = pipeName;
        _log = log;
        _sequence = 0;
    }

    /// <summary>
    /// Konstruktor khusus tes (H-T1): pipe sudah terhubung — NamedPipeClientStream
    /// yang sudah Connect ke pipe bernama .NET asli di tes. Melewati guard
    /// Windows dan pembuatan pipe agar logika pengiriman (framing, sequence
    /// monotonik, penanganan respons) bisa diuji di Linux; perilaku produksi
    /// (ctor publik) tidak berubah. <paramref name="pipeName"/> tetap disimpan
    /// agar ConnectAsync bisa menyambung ulang setelah invalid_sequence.
    /// </summary>
    internal StateTransitionSender(NamedPipeClientStream connectedPipe, int sessionId, string pipeName, Action<string>? log = null)
    {
        _pipe = connectedPipe ?? throw new ArgumentNullException(nameof(connectedPipe));
        _sessionId = sessionId;
        _pipeName = pipeName;
        _log = log;
    }

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (IsConnected)
            return;

        lock (_pipeLock)
        {
            if (IsConnected) return;
            DisposePipeUnlocked();
        }

        var delaySeconds = 1;
        while (!cancellationToken.IsCancellationRequested)
        {
            NamedPipeClientStream? pipeToDispose = null;
            try
            {
                _log?.Invoke($"Menghubungkan Service pipe={_pipeName} (retry dalam {delaySeconds} detik).");
                var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut,
                    PipeOptions.Asynchronous);
                await pipe.ConnectAsync(2000, cancellationToken).ConfigureAwait(false);

                lock (_pipeLock)
                {
                    if (_disposed)
                    {
                        pipeToDispose = pipe;
                        return;
                    }
                    _pipe = pipe;
                }

                if (pipeToDispose is not null)
                {
                    await pipeToDispose.DisposeAsync().ConfigureAwait(false);
                    return;
                }

                await SendHelloInternalAsync(cancellationToken).ConfigureAwait(false);
                _log?.Invoke($"Terhubung ke Service pipe={_pipeName} (session={_sessionId}).");
                return;
            }
            catch (UnauthorizedAccessException ex)
            {
                _log?.Invoke($"AKSES DITOLAK: Tidak boleh connect ke pipe Service={_pipeName} (session={_sessionId}). Detail: {ex.Message}. Mencoba lagi dalam {delaySeconds} detik.");
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds), cancellationToken).ConfigureAwait(false);
                delaySeconds = Math.Min(delaySeconds * 2, 30);
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or ObjectDisposedException)
            {
                _log?.Invoke($"Service belum siap; mencoba lagi dalam {delaySeconds} detik ({ex.GetType().Name}).");
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds), cancellationToken).ConfigureAwait(false);
                delaySeconds = Math.Min(delaySeconds * 2, 30);
            }
        }
    }

    /// <summary>
    /// Result of sending a state transition to the Service.
    /// </summary>
    public sealed record SendResult
    {
        public bool Success { get; init; }
        public bool IsInvalidSequence { get; init; }
        public bool IsExplicitlyRejected { get; init; }
        public string? ErrorMessage { get; init; }

        public static SendResult Ok { get; } = new() { Success = true };
        public static SendResult ForInvalidSequence(string? message = null) => new() { Success = false, IsInvalidSequence = true, ErrorMessage = message };
        public static SendResult ForExplicitRejection(string? errorCode, string? errorMessage) => new()
        {
            Success = false,
            IsExplicitlyRejected = true,
            ErrorMessage = errorMessage
        };
        public static SendResult ForFailure(string? message) => new() { Success = false, ErrorMessage = message };
    }

    /// <summary>
    /// Kirim pesan heartbeat ke Service (H-C1). Memakai monotonic sequence
    /// yang sama dengan state_transition agar urutan per sesi tetap monotonik.
    /// Best-effort dan tidak pernah melempar: bila pipe belum terhubung,
    /// langsung false TANPA mencoba reconnect — reconnect adalah urusan
    /// pengiriman state_transition / ConnectAsync di awal loop, supaya
    /// heartbeat tidak memblokir loop observasi dalam retry connect.
    /// True hanya bila Service menjawab heartbeat_ack.
    /// </summary>
    public async Task<bool> SendHeartbeatAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        try
        {
            NamedPipeClientStream pipe;
            lock (_pipeLock)
            {
                if (_pipe is not { IsConnected: true })
                    return false;
                pipe = _pipe;
            }

            var sequence = Interlocked.Increment(ref _sequence);
            var message = new
            {
                protocol_version = 1,
                type = "heartbeat",
                session_id = _sessionId.ToString(),
                monotonic_sequence = sequence,
                sent_at = DateTimeOffset.UtcNow
            };

            var payload = JsonSerializer.SerializeToUtf8Bytes(message, _jsonOptions);

            // Timeout pengiriman pipe 5 detik, sama seperti state_transition.
            using var writeCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, writeCts.Token);

            await LengthPrefixedFraming.WriteAsync(pipe, payload, linkedCts.Token)
                .ConfigureAwait(false);

            var frame = await LengthPrefixedFraming.ReadAsync(pipe, linkedCts.Token)
                .ConfigureAwait(false);
            if (frame is null)
                throw new EndOfStreamException("Service menutup koneksi saat membaca respons heartbeat.");

            var response = JsonSerializer.Deserialize<PipeResponse>(frame, _jsonOptions);
            if (response is null || !response.Accepted || response.Type != "heartbeat_ack")
            {
                _log?.Invoke($"Heartbeat ditolak Service: {response?.ErrorCode} - {response?.ErrorMessage}");
                if (response?.ErrorCode == "invalid_sequence")
                {
                    Interlocked.Exchange(ref _sequence, 0);
                    await DisconnectInternalAsync().ConfigureAwait(false);
                }
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"Gagal mengirim heartbeat ke Service: {ex.Message}");
            return false;
        }
    }

    public async ValueTask<SendResult> SendStateTransitionAsync(
        StateTransitionEvent transitionEvent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transitionEvent);
        ObjectDisposedException.ThrowIf(_disposed, this);

        try
        {
            return await SendStateTransitionInternalAsync(transitionEvent, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"Gagal mengirim state transition ke Service: {ex.Message}");
            return SendResult.ForFailure(ex.Message);
        }
    }

    public bool IsConnected
    {
        get
        {
            lock (_pipeLock)
            {
                return _pipe is { IsConnected: true };
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed) return ValueTask.CompletedTask;
        _disposed = true;

        lock (_pipeLock)
        {
            DisposePipeUnlocked();
        }
        return ValueTask.CompletedTask;
    }

    private async Task<SendResult> SendStateTransitionInternalAsync(
        StateTransitionEvent transitionEvent,
        CancellationToken cancellationToken)
    {
        await EnsureConnectedAsync(cancellationToken).ConfigureAwait(false);

        NamedPipeClientStream pipe;
        lock (_pipeLock)
        {
            pipe = _pipe ?? throw new InvalidOperationException("Pipe Service tidak tersedia.");
        }

        var sequence = Interlocked.Increment(ref _sequence);
        var sentAt = DateTimeOffset.UtcNow;

        var message = new
        {
            protocol_version = 1,
            type = "state_transition",
            session_id = _sessionId.ToString(),
            transition_event = new
            {
                timestamp = transitionEvent.Timestamp,
                state = transitionEvent.State,
                app = transitionEvent.App,
                title = transitionEvent.Title
            },
            monotonic_sequence = sequence,
            sent_at = sentAt
        };

        var payload = JsonSerializer.SerializeToUtf8Bytes(message, _jsonOptions);

        // Timeout pengiriman pipe 5 detik agar loop observasi tidak diam selamanya
        // saat Service tidak merespons / pipe macet.
        using var writeCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var writeCtsToken = writeCts.Token;

        await LengthPrefixedFraming.WriteAsync(pipe, payload, writeCtsToken)
            .ConfigureAwait(false);

        var frame = await LengthPrefixedFraming.ReadAsync(pipe, writeCtsToken)
            .ConfigureAwait(false);
        if (frame is null)
            throw new EndOfStreamException("Service menutup koneksi saat membaca respons.");

        var response = JsonSerializer.Deserialize<PipeResponse>(frame, _jsonOptions);
        if (response is null || !response.Accepted)
        {
            _log?.Invoke($"State transition ditolak Service: {response?.ErrorCode} - {response?.ErrorMessage}");
            if (response?.ErrorCode == "invalid_sequence")
            {
                // Temuan 6: Reset sequence dan disconnect saat invalid_sequence
                Interlocked.Exchange(ref _sequence, 0);
                await DisconnectInternalAsync().ConfigureAwait(false);
                return SendResult.ForInvalidSequence(response.ErrorMessage);
            }
            if (response?.ErrorCode?.StartsWith("ignored_") == true)
            {
                // Service secara eksplisit menolak event (guard locked, stale timestamp, sleep_hibernate)
                // Data ini tidak valid untuk timeline Service — jangan masukkan antrean offline.
                return SendResult.ForExplicitRejection(response.ErrorCode, response.ErrorMessage);
            }
            return SendResult.ForFailure(response?.ErrorMessage);
        }

        return SendResult.Ok;
    }

    private async Task SendHelloInternalAsync(CancellationToken cancellationToken)
    {
        NamedPipeClientStream pipe;
        lock (_pipeLock)
        {
            pipe = _pipe ?? throw new InvalidOperationException("Pipe Service tidak tersedia.");
        }

        var message = new
        {
            protocol_version = 1,
            type = "hello",
            session_id = _sessionId.ToString(),
            monotonic_sequence = (long?)null,
            sent_at = DateTimeOffset.UtcNow
        };

        var payload = JsonSerializer.SerializeToUtf8Bytes(message, _jsonOptions);
        await LengthPrefixedFraming.WriteAsync(pipe, payload, cancellationToken)
            .ConfigureAwait(false);

        var frame = await LengthPrefixedFraming.ReadAsync(pipe, cancellationToken)
            .ConfigureAwait(false);
        if (frame is null)
            throw new EndOfStreamException("Service menutup koneksi saat handshake hello.");

        var response = JsonSerializer.Deserialize<PipeResponse>(frame, _jsonOptions);
        if (response is null || !response.Accepted || response.Type != "welcome")
            throw new InvalidOperationException(
                $"Handshake hello ditolak Service: type={response?.Type}, code={response?.ErrorCode}, msg={response?.ErrorMessage}");
    }

    private async Task EnsureConnectedAsync(CancellationToken cancellationToken)
    {
        lock (_pipeLock)
        {
            if (_pipe is { IsConnected: true }) return;
            DisposePipeUnlocked();
        }

        await ConnectAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task DisconnectInternalAsync()
    {
        lock (_pipeLock)
        {
            DisposePipeUnlocked();
        }
        await Task.CompletedTask;
    }

    private void DisposePipeUnlocked()
    {
        if (_pipe is not null)
        {
            try { _pipe.Dispose(); }
            catch { /* dispose gagal tidak boleh mencegah cleanup */ }
            _pipe = null;
        }
    }

    private sealed record PipeResponse
    {
        public int ProtocolVersion { get; init; }
        public string Type { get; init; } = string.Empty;
        public string SessionId { get; init; } = string.Empty;
        public bool Accepted { get; init; }
        public string? ErrorCode { get; init; }
        public string? ErrorMessage { get; init; }
    }
}