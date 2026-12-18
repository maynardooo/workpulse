using System.Reflection;
using Xunit;

namespace MonitoringKantor.Agent.Tests;

/// <summary>
/// Placeholder Milestone 1 — smoke test bahwa assembly Agen bisa dimuat.
/// Diganti test nyata di Milestone 2 (port logika activity_logger.py).
/// </summary>
public sealed class ScaffoldTests
{
    [Fact]
    public void AgentAssembly_Loads()
    {
        var assembly = Assembly.Load("MonitorAgent");
        Assert.NotNull(assembly);
    }
}
