using System.Runtime.Versioning;
using System.Security.Principal;
using MonitoringKantor.Browser;

namespace MonitoringKantor.Agent;

[SupportedOSPlatform("windows")]
public static class BrowserAgentRuntime
{
    public static BrowserPipeServer CreateServer(BrowserStateCache cache, Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var sid = WindowsIdentity.GetCurrent().User?.Value ??
            throw new InvalidOperationException("SID pengguna Agen tidak tersedia untuk named pipe browser.");
        return new BrowserPipeServer(BrowserPipeNames.ForUserSid(sid), cache, log);
    }
}
