using MonitoringKantor.Service;
using Xunit;

namespace MonitoringKantor.Service.Tests;

/// <summary>
/// Placeholder Milestone 1 — smoke test bahwa assembly Service bisa dimuat.
/// Diganti test nyata di Milestone 2 (domain/storage) dan Milestone 3 (IPC).
/// </summary>
public sealed class ScaffoldTests
{
    [Fact]
    public void WorkerType_Exists()
    {
        Assert.NotNull(typeof(MonitorWorker));
    }
}
