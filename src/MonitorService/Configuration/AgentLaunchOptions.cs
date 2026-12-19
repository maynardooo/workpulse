using System.ComponentModel.DataAnnotations;

namespace MonitoringKantor.Service.Configuration;

/// <summary>
/// Opsi peluncuran proses Agent via CreateProcessAsUser.
/// </summary>
public sealed class AgentLaunchOptions
{
    /// <summary>
    /// Argumen command line tambahan untuk Agent (opsional, mis. "--agent-id {SID}").
    /// </summary>
    public string AdditionalArguments { get; set; } = string.Empty;

    /// <summary>
    /// Environment variables tambahan yang disetel untuk proses Agent (key=value, dipisahkan ';').
    /// </summary>
    public string AdditionalEnvironmentVariables { get; set; } = string.Empty;

    /// <summary>
    /// Timeout (ms) menunggu proses Agent mulai (CreateProcessAsUser return). Default 10000.
    /// </summary>
    [Range(1000, 60000)]
    public int ProcessStartTimeoutMs { get; set; } = 10000;
}