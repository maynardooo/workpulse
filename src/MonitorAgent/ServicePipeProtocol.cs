using System.Text.Json;
using MonitoringKantor.Core.Domain;

namespace MonitoringKantor.Agent.Ipc;

/// <summary>
/// Tipe protokol dan serializer untuk komunikasi Agen → Service melalui Named Pipe.
/// Wire-compatible dengan <see cref="MonitoringKantor.Service.IPC.AgentProtocolSerializer"/>
/// (sama-sama menggunakan <c>JsonNamingPolicy.SnakeCaseLower</c> dan
/// <c>PropertyNameCaseInsensitive = true</c>).
///
/// Tipe ini didefinisikan di Agen (bukan di Service) karena <c>MonitorAgent.csproj</c>
/// tidak mereference <c>MonitorService.csproj</c> — arsitektur sengaja mengarahkan
/// dependensi satu arah: Service → Core/Browser, Agent → Core/Browser.
/// </summary>
public static class ServicePipeProtocol
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true
    };

    public static byte[] SerializeRequest(AgentMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return JsonSerializer.SerializeToUtf8Bytes(message, Options);
    }

    public static AgentResponse DeserializeResponse(ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty)
            throw new ArgumentException("Payload respons Service kosong.", nameof(payload));
        try
        {
            var response = JsonSerializer.Deserialize<AgentResponse>(payload, Options);
            if (response is null)
                throw new ArgumentException("Payload respons Service berisi null.", nameof(payload));
            return response;
        }
        catch (JsonException ex)
        {
            throw new ArgumentException("JSON respons Service tidak valid.", nameof(payload), ex);
        }
    }

    public sealed record AgentMessage
    {
        public int ProtocolVersion { get; init; }
        public string Type { get; init; } = string.Empty;
        public string SessionId { get; init; } = string.Empty;
        public AgentObservation? Observation { get; init; }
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
}