using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.Versioning;
using MonitoringKantor.Browser;
using MonitoringKantor.Core.Domain;
using MonitoringKantor.Agent.Ipc;

namespace MonitoringKantor.Agent;

/// <summary>
/// Klien Named Pipe dari MonitorAgent ke Windows Service.
/// Mengirim observasi (dan handshake <c>hello</c>) ke pipe
/// <c>MonitoringKantor.Agent.{SessionId}</c> yang didengarkan Service.
///
/// Fitur:
/// - Retry dengan backoff eksponensial saat Service belum siap / pipe belum ada.
/// - Reconnect otomatis saat pipe putus (Service restart), tanpa crash Agent.
/// - Framing length-prefixed yang sama dengan sisi Service.
/// - Monotonic sequence per pengiriman observation (diawali dari 1).
/// - Semua kegagalan di-log dan ditangkap internal; tidak melempar exception ke luar
///   agar Agent tidak crash saat Service tidak tersedia.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ServicePipeClient : IAsyncDisposable
{
    private readonly string _pipeName;
    private readonly int _sessionId;
    private readonly Action<string>? _log;
    private long _sequence;

    private NamedPipeClientStream? _pipe;
    private readonly object _pipeLock = new();
    private bool _disposed;

    public ServicePipeClient(Action<string>? log = null)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("ServicePipeClient hanya berjalan di Windows.");

        _sessionId = Process.GetCurrentProcess().SessionId;
        _pipeName = $"MonitoringKantor.Agent.{_sessionId}";
        _log = log;
        _sequence = 0;
    }

    /// <summary>
    /// Membuka koneksi ke pipe Service dan melakukan handshake <c>hello</c>.
    /// Retry dengan backoff eksponensial (1s → 2s → … → 30s maksimal) sampai
    /// token dibatalkan atau koneksi berhasil.
    /// </summary>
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
                // Akses ditolak: pipe ada tetapi security descriptor tidak mengizinkan
                // user sesi ini connect. Ini bukan "Service belum siap" — retry tidak
                // akan membantu kalau ACL tidak diperbaiki. Log sebagai Warning yang jelas.
                _log?.Invoke($"AKSES DITOLAK: Tidak boleh connect ke pipe Service={_pipeName} (session={_sessionId}, user SID diperlukan). Detail: {ex.Message}. Mencoba lagi dalam {delaySeconds} detik.");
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
    /// Mengirim satu observasi ke Service. Jika koneksi belum ada atau sudah putus,
    /// akan mencoba reconnect otomatis sebelum mengirim. Semua kegagalan di-log dan
    /// ditangkap internal; metode ini tidak melempar exception ke caller.
    /// </summary>
    public async Task SendObservationAsync(AgentObservation observation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(observation);
        ObjectDisposedException.ThrowIf(_disposed, this);

        try
        {
            await SendObservationInternalAsync(observation, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"Gagal mengirim observasi ke Service: {ex.Message}");
        }
    }

    /// <summary>
    /// True jika pipe saat ini terhubung.
    /// </summary>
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

    /// <summary>
    /// Kirim observasi dengan asumsi caller sudah memastikan non-null dan belum disposed.
    /// Melempar exception jika koneksi gagal (dangkap oleh <see cref="SendObservationAsync"/>).
    /// </summary>
    private async Task SendObservationInternalAsync(AgentObservation observation,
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

        var message = new ServicePipeProtocol.AgentMessage
        {
            ProtocolVersion = 1,
            Type = "observation",
            SessionId = _sessionId.ToString(),
            Observation = observation,
            MonotonicSequence = sequence,
            SentAt = sentAt
        };

        var payload = ServicePipeProtocol.SerializeRequest(message);

        await LengthPrefixedFraming.WriteAsync(pipe, payload, cancellationToken)
            .ConfigureAwait(false);

        var frame = await LengthPrefixedFraming.ReadAsync(pipe, cancellationToken)
            .ConfigureAwait(false);
        if (frame is null)
            throw new EndOfStreamException("Service menutup koneksi saat membaca respons.");

        var response = ServicePipeProtocol.DeserializeResponse(frame.Value.Span);
        if (!response.Accepted)
        {
            _log?.Invoke($"Observasi ditolak Service: {response.ErrorCode} - {response.ErrorMessage}");
            // Jika sequence ditolak (duplikat/urutan salah), reset sequence dan putuskan
            // koneksi agar handshake berikutnya memulai ulang validator di sisi Service.
            if (response.ErrorCode == "invalid_sequence")
            {
                Interlocked.Exchange(ref _sequence, 0);
                await DisconnectInternalAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task SendHelloInternalAsync(CancellationToken cancellationToken)
    {
        NamedPipeClientStream pipe;
        lock (_pipeLock)
        {
            pipe = _pipe ?? throw new InvalidOperationException("Pipe Service tidak tersedia.");
        }

        var message = new ServicePipeProtocol.AgentMessage
        {
            ProtocolVersion = 1,
            Type = "hello",
            SessionId = _sessionId.ToString(),
            MonotonicSequence = null,
            SentAt = DateTimeOffset.UtcNow
        };

        var payload = ServicePipeProtocol.SerializeRequest(message);
        await LengthPrefixedFraming.WriteAsync(pipe, payload, cancellationToken)
            .ConfigureAwait(false);

        var frame = await LengthPrefixedFraming.ReadAsync(pipe, cancellationToken)
            .ConfigureAwait(false);
        if (frame is null)
            throw new EndOfStreamException("Service menutup koneksi saat handshake hello.");

        var response = ServicePipeProtocol.DeserializeResponse(frame.Value.Span);
        if (!response.Accepted || response.Type != "welcome")
            throw new InvalidOperationException(
                $"Handshake hello ditolak Service: type={response.Type}, code={response.ErrorCode}, msg={response.ErrorMessage}");
    }

    /// <summary>
    /// Memastikan koneksi aktif. Jika pipe null atau tidak terhubung, buat koneksi baru.
    /// </summary>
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
}