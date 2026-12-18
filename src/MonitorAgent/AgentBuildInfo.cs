namespace MonitoringKantor.Agent;

public static class AgentBuildInfo
{
#if DEBUG
    public const bool DebugOutputAvailable = true;
#else
    public const bool DebugOutputAvailable = false;
#endif
}
