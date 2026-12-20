using System.Text.Json;
using System.Text.Json.Serialization;

namespace WorkPulse.Core.Serialization;

/// <summary>
/// Satu sumber kebenaran untuk opsi serialisasi JSON protokol IPC Agent → Service.
/// Menggunakan snake_case untuk property name dan string enum untuk ComputerState.
/// Dipakai oleh StateTransitionSender (Agent) dan AgentProtocolSerializer (Service)
/// untuk memastikan kompatibilitas round-trip tanpa mapping manual.
/// </summary>
public static class AgentProtocolJsonOptions
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) }
    };
}