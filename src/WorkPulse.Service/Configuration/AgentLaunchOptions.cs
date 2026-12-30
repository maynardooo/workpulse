using System.ComponentModel.DataAnnotations;

namespace WorkPulse.Service.Configuration;

/// <summary>
/// Opsi peluncuran Agent ke sesi pengguna.
/// </summary>
public sealed class AgentLaunchOptions
{
    /// <summary>
    /// Argumen tambahan untuk Agent (mis. --agent-id &lt;SID&gt;).
    /// </summary>
    public string? ExtraArgs { get; set; }
}