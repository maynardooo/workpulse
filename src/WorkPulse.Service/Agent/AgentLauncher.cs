using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Threading;
using Microsoft.Extensions.Logging;
using WorkPulse.Service.Session;

namespace WorkPulse.Service.Agent;

/// <summary>
/// Implementasi <see cref="IAgentLauncher"/> yang meluncurkan WorkPulseAgent.exe
/// di sesi pengguna via CreateProcessAsUser.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class AgentLauncher : IAgentLauncher
{
    private readonly ILogger<AgentLauncher> _logger;
    private readonly string _agentExePath;
    private readonly string _agentWorkingDir;

    public AgentLauncher(ILogger<AgentLauncher> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _agentExePath = @"C:\Program Files\WorkPulse\WorkPulseAgent.exe";
        _agentWorkingDir = @"C:\Program Files\WorkPulse";
    }

    public Task<AgentProcessInfo> LaunchAgentAsync(SessionInfo sessionInfo, CancellationToken cancellationToken = default)
    {
        if (sessionInfo.UserToken == System.IntPtr.Zero)
            throw new ArgumentException("UserToken tidak valid.", nameof(sessionInfo));

        // TODO: Implementasi CreateProcessAsUser sebenarnya (P/Invoke)
        // Untuk sekarang, kembalikan info dummy agar kompilasi berhasil.
        var info = AgentProcessInfo.Create(0, sessionInfo.SessionId, sessionInfo.UserSid, System.IntPtr.Zero);
        return Task.FromResult(info);
    }

    public Task<bool> StopAgentAsync(AgentProcessInfo processInfo, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(false);
    }

    public bool IsProcessAlive(AgentProcessInfo processInfo)
    {
        return !processInfo.HasExited;
    }
}