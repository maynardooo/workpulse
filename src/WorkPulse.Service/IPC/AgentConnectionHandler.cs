using System.Text.Json;
using Microsoft.Extensions.Logging;
using WorkPulse.Core.Domain;
using WorkPulse.Core.Serialization;
using WorkPulse.Service.Agent;
using WorkPulse.Service.IPC;

namespace WorkPulse.Service.IPC;

/// <summary>
/// Menangani satu koneksi pipe Agen: membaca frame, memproses handshake/state_transition,
/// dan mengirim ack/error.
/// </summary>
public sealed class AgentConnectionHandler
{
    private readonly IStateTransitionHandler _stateTransitionHandler;
    private readonly ILogger _logger;
    private readonly MonotonicSequenceValidator _monotonicValidator;
    private IAgentHeartbeatNotifier _heartbeatNotifier = NullAgentHeartbeatNotifier.Instance;

    public AgentConnectionHandler(
        IStateTransitionHandler stateTransitionHandler,
        ILogger<AgentConnectionHandler> logger,
        MonotonicSequenceValidator monotonicValidator)
    {
        _stateTransitionHandler = stateTransitionHandler ?? throw new ArgumentNullException(nameof(stateTransitionHandler));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _monotonicValidator = monotonicValidator ?? throw new ArgumentNullException(nameof(monotonicValidator));
    }

    public async Task RunAsync(Stream connection, string clientId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (string.IsNullOrWhiteSpace(clientId)) throw new ArgumentException("clientId wajib diisi.", nameof(clientId));

        while (!cancellationToken.IsCancellationRequested)
        {
            AgentMessage? message;
            try
            {
                message = await ReadAsync(connection, _logger, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Gagal membaca pesan Agen pada client {ClientId}: {Message}", clientId, ex.Message);
                return;
            }

            if (message is null)
            {
                _logger.LogInformation("Klien Agen {ClientId} memutuskan koneksi (EOF).", clientId);
                return;
            }

            _logger.LogInformation("Pesan Agen diterima dari {ClientId}: type={Type}, session_id={SessionId}",
                clientId, message.Type, message.SessionId);

            AgentResponse response;
            try
            {
                response = await HandleAsync(message, clientId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Gagal memproses pesan Agen {Type} pada client {ClientId}: {Message}", message.Type, clientId, ex.Message);
                response = new AgentResponse { ProtocolVersion = 1, Type = "error", SessionId = message.SessionId, Accepted = false, ErrorCode = "invalid_message", ErrorMessage = ex.Message };
            }

            try
            {
                await WriteAsync(connection, response, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Gagal menulis respones Agen pada client {ClientId}: {Message}", clientId, ex.Message);
                return;
            }
        }
    }

    private async Task<AgentResponse> HandleAsync(AgentMessage message, string clientId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        cancellationToken.ThrowIfCancellationRequested();

        if (message.ProtocolVersion != 1)
            throw new ArgumentException("Versi protokol tidak didukung.");
        if (string.IsNullOrWhiteSpace(message.SessionId))
            throw new ArgumentException("session_id wajib diisi.");

        switch (message.Type)
        {
            case "hello":
                _monotonicValidator.ResetSession(message.SessionId);
                _logger.LogInformation("Handshake hello diterima dari {ClientId}, session_id={SessionId} → welcome.",
                    clientId, message.SessionId);
                return new AgentResponse { ProtocolVersion = 1, Type = "welcome", SessionId = message.SessionId, Accepted = true };
            case "state_transition":
                if (!TryValidateSequence(message.SessionId, message.MonotonicSequence, out var transitionError))
                {
                    return transitionError;
                }

                if (message.TransitionEvent is null)
                    throw new ArgumentException("transition_event wajib diisi untuk tipe state_transition.");
                var result = await _stateTransitionHandler.HandleAsync(message.TransitionEvent, cancellationToken).ConfigureAwait(false);
                if (result.Applied)
                {
                    _logger.LogInformation("Transisi state diterima dari {ClientId}, session_id={SessionId}, state={State}, app={App}",
                        clientId, message.SessionId, message.TransitionEvent.State, message.TransitionEvent.App);
                    return new AgentResponse { ProtocolVersion = 1, Type = "ack", SessionId = message.SessionId, Accepted = true };
                }
                else
                {
                    _logger.LogWarning("Transisi state ditolak Service dari {ClientId}, session_id={SessionId}, state={State}, app={App}, alasan={IgnoreReason}, code={ErrorCode}",
                        clientId, message.SessionId, message.TransitionEvent.State, message.TransitionEvent.App, result.IgnoreReason, result.ErrorCode);
                    return new AgentResponse
                    {
                        ProtocolVersion = 1,
                        Type = "error",
                        SessionId = message.SessionId,
                        Accepted = false,
                        ErrorCode = result.ErrorCode,
                        ErrorMessage = result.IgnoreReason
                    };
                }
            case "heartbeat":
                if (!TryValidateSequence(message.SessionId, message.MonotonicSequence, out var heartbeatError))
                {
                    return heartbeatError;
                }

                await _heartbeatNotifier.NotifyHeartbeat(message.SessionId, message.MonotonicSequence ?? 0, message.SentAt).ConfigureAwait(false);
                return new AgentResponse { ProtocolVersion = 1, Type = "heartbeat_ack", SessionId = message.SessionId, Accepted = true };
            default:
                throw new ArgumentException($"Tipe pesan tidak didukung: {message.Type}");
        }
    }

    public void SetHeartbeatNotifier(IAgentHeartbeatNotifier heartbeatNotifier)
    {
        _heartbeatNotifier = heartbeatNotifier ?? throw new ArgumentNullException(nameof(heartbeatNotifier));
    }

    private bool TryValidateSequence(string sessionId, long? sequence, out AgentResponse errorResponse)
    {
        var baseResponse = new AgentResponse { ProtocolVersion = 1, Type = "error", SessionId = sessionId, Accepted = false, ErrorCode = "invalid_sequence" };
        if (sequence is null || sequence.Value <= 0)
        {
            _logger.LogWarning("Monotonic sequence tidak valid untuk {SessionId}: {Sequence}", sessionId, sequence);
            errorResponse = baseResponse with { ErrorMessage = "monotonic_sequence wajib valid dan naik." };
            return false;
        }

        if (!_monotonicValidator.TryValidate(sessionId, sequence.Value, out var duplicate))
        {
            errorResponse = baseResponse with { ErrorMessage = duplicate ? "monotonic_sequence duplikat." : "monotonic_sequence melanggar urutan." };
            _logger.LogWarning("Monotonic sequence ditolak untuk {SessionId}: {Sequence}", sessionId, sequence);
            return false;
        }

        errorResponse = baseResponse with { ErrorMessage = "monotonic_sequence wajib valid dan naik." };
        return true;
    }

    private static async ValueTask<AgentMessage?> ReadAsync(Stream stream, ILogger logger, CancellationToken cancellationToken)
    {
        var frame = await LengthPrefixedFraming.ReadAsync(stream, cancellationToken).ConfigureAwait(false);
        if (frame is null) return null;
        return AgentProtocolSerializer.Deserialize(frame.AsSpan(), logger);
    }

    private static async ValueTask WriteAsync(Stream stream, AgentResponse response, CancellationToken cancellationToken)
    {
        var payload = AgentProtocolSerializer.SerializeResponse(response);
        await LengthPrefixedFraming.WriteAsync(stream, payload, cancellationToken).ConfigureAwait(false);
    }
}

public static class AgentProtocolSerializer
{
    /// <summary>
    /// Menggunakan opsi yang didefinisikan di WorkPulse.Core.Serialization.AgentProtocolJsonOptions
    /// sebagai satu sumber kebenaran untuk serialisasi JSON.
    /// </summary>
    private static readonly JsonSerializerOptions Options = AgentProtocolJsonOptions.Options;

    public static byte[] SerializeResponse(AgentResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        return JsonSerializer.SerializeToUtf8Bytes(response, Options);
    }

    public static AgentMessage Deserialize(ReadOnlySpan<byte> payload, ILogger? logger = null)
    {
        if (payload.IsEmpty) throw new ArgumentException("Payload Agen kosong.");
        try
        {
            var message = JsonSerializer.Deserialize<AgentMessage>(payload, Options);
            if (message is null) throw new ArgumentException("Payload Agen berisi null.");
            return message;
        }
        catch (JsonException ex)
        {
            // Fase 5.2: JANGAN log isi payload mentah — pesan Agent membawa
            // judul jendela (temuan N1-priv, dicatat di docs/ERROR-CODES.md
            // §1 sebagai satu-satunya pengecualian yang tersisa). Panjang
            // payload saja cukup untuk diagnosis (batas frame 1 MiB,
            // WP-PIPE-004); detail kegagalan ada di exception.
            logger?.LogWarning(ex, "Gagal mendeserialisasi pesan Agen ({PayloadLength} byte).",
                payload.Length);
            throw new ArgumentException("JSON pesan Agen tidak valid.", ex);
        }
    }
}

public sealed record AgentMessage
{
    public int ProtocolVersion { get; init; }
    public string Type { get; init; } = string.Empty;
    public string SessionId { get; init; } = string.Empty;
    public StateTransitionEvent? TransitionEvent { get; init; }
    public long? MonotonicSequence { get; init; }
    public DateTimeOffset? SentAt { get; init; }
}

public sealed record AgentResponse
{
    public int ProtocolVersion { get; init; }
    public string Type { get; init; } = string.Empty;
    public string SessionId { get; init; } = string.Empty;
    public bool Accepted { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
}

public interface IAgentHeartbeatNotifier
{
    Task NotifyHeartbeat(string sessionId, long sequence, DateTimeOffset? sentAt);
}

public sealed class AgentHeartbeatNotifier : IAgentHeartbeatNotifier
{
    private readonly IAgentWatchdog _watchdog;
    private readonly ILogger _logger;

    public AgentHeartbeatNotifier(IAgentWatchdog watchdog, ILogger<AgentHeartbeatNotifier> logger)
    {
        _watchdog = watchdog ?? throw new ArgumentNullException(nameof(watchdog));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task NotifyHeartbeat(string sessionId, long sequence, DateTimeOffset? sentAt)
    {
        try
        {
            // Pakai waktu kirim dari pesan bila ada (Agent dan Service jalan
            // di mesin yang sama, jadi jamnya sama): kesegaran heartbeat
            // diukur dari saat Agent mengirimnya, bukan saat Service sempat
            // memprosesnya — dan ini membuat rantai ini bisa diuji dengan
            // jam palsu. Fallback ke waktu terima bila pesan tanpa sent_at.
            await _watchdog.UpdateHeartbeatAsync(sessionId, sentAt ?? DateTime.UtcNow).ConfigureAwait(false);
            _logger.LogDebug("Heartbeat received for {SessionId}: sequence={Sequence}", sessionId, sequence);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Gagal memperbarui heartbeat untuk {SessionId}", sessionId);
        }
    }
}

internal sealed class NullAgentHeartbeatNotifier : IAgentHeartbeatNotifier
{
    public static NullAgentHeartbeatNotifier Instance { get; } = new NullAgentHeartbeatNotifier();
    private NullAgentHeartbeatNotifier() { }
    public Task NotifyHeartbeat(string sessionId, long sequence, DateTimeOffset? sentAt) => Task.CompletedTask;
}