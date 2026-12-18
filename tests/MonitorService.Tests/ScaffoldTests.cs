using MonitoringKantor.Service;
using Xunit;

namespace MonitoringKantor.Service.Tests;

/// <summary>
/// Smoke test assembly Service; domain/storage diuji pada proyek Core.Tests.
/// </summary>
public sealed class ScaffoldTests
{
    [Fact]
    public void WorkerType_Exists()
    {
        Assert.NotNull(typeof(MonitorWorker));
    }
}
