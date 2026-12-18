using System.Reflection;
using Xunit;

namespace MonitoringKantor.Agent.Tests;

/// <summary>
/// Smoke test assembly Agen; perilaku collector/domain diuji pada test terpisah.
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
