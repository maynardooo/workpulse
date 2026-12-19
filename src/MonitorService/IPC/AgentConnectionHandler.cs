using System.IO.Pipelines;
using System.Text.Json;
using MonitoringKantor.Browser;
using Microsoft.Extensions.Logging;
using MonitoringKantor.Core.Domain;
using MonitoringKantor.Service.IPC.Fakes;

namespace MonitoringKantor.Service.IPC;

/// <summary>
/// Menangani satu koneksi pipe Agen: membaca frame, memproses handshake/observation,
/// dan mengirim ack/error. Mengikuti pola framing BrowserConnectionHandler.
/// </summary>
public sealed class AgentConnectionHandler
{
    private readonly IAgentObservationStore _observationStore;
    private readonly ILogger _logger;

    public AgentConnectionHandler(IAgentObservationStore observationStore, ILogger<AgentConnectionHandler> logger)
    {
        _observationStore = observationStore ?? throw new ArgumentNullException(nameof(observationStore));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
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
                message = await ReadAsync(connection, cancellationToken).ConfigureAwait(false);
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
                return;
            }

            AgentResponse response;
            try
            {
                response = await HandleAsync(message, cancellationToken).ConfigureAwait(false);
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

    private async Task<AgentResponse> HandleAsync(AgentMessage message, CancellationToken cancellationToken)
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
                return new AgentResponse { ProtocolVersion = 1, Type = "welcome", SessionId = message.SessionId, Accepted = true };
            case "observation":
                if (message.Observation is null)
                    throw new ArgumentException("observation wajib diisi untuk tipe observation.");
                await _observationStore.ProcessAsync(message.Observation, cancellationToken).ConfigureAwait(false);
                return new AgentResponse { ProtocolVersion = 1, Type = "ack", SessionId = message.SessionId, Accepted = true };
            default:
                throw new ArgumentException($"Tipe pesan tidak didukung: {message.Type}");
        }
    }

    private static async ValueTask<AgentMessage?> ReadAsync(Stream stream, CancellationToken cancellationToken)
    {
        var frame = await LengthPrefixedFraming.ReadAsync(stream, cancellationToken).ConfigureAwait(false);
        if (frame is null) return null;
        return AgentProtocolSerializer.Deserialize(frame.Value.Span);
    }

    private static async ValueTask WriteAsync(Stream stream, AgentResponse response, CancellationToken cancellationToken)
    {
        var payload = AgentProtocolSerializer.SerializeResponse(response);
        await LengthPrefixedFraming.WriteAsync(stream, payload, cancellationToken).ConfigureAwait(false);
    }
}

public static class AgentProtocolSerializer
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true
    };

    public static byte[] SerializeResponse(AgentResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        return JsonSerializer.SerializeToUtf8Bytes(response, Options);
    }

    public static AgentMessage Deserialize(ReadOnlySpan<byte> payload)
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
            throw new ArgumentException("JSON pesan Agen tidak valid.", ex);
        }
    }
}

public sealed record AgentMessage
{
    public int ProtocolVersion { get; init; }
    public string Type { get; init; } = string.Empty;
    public string SessionId { get; init; } = string.Empty;
    public AgentObservation? Observation { get; init; }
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
