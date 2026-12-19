using MonitoringKantor.Core.Domain;
using MonitoringKantor.Service.IPC;

namespace MonitoringKantor.Service.IPC.Fakes;

/// <summary>
/// Fake <see cref="IAgentObservationStore"/> untuk pengujian unit Service
/// tanpa memakai <see cref="MonitoringKantor.Core.Collection.MonitoringCoordinator"/> atau
/// <see cref="MonitoringKantor.Core.Storage.IDailyReportStore"/> sunguhan.
/// </summary>
public sealed class FakeAgentObservationStore : IAgentObservationStore
{
    public List<AgentObservation> Observations { get; } = new();
    public int CallCount { get; private set; }
    public bool Disposed { get; private set; }

    public Task ProcessAsync(AgentObservation observation, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(observation);
        CallCount++;
        Observations.Add(observation);
        return Task.CompletedTask;
    }

    public void Dispose() => Disposed = true;

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}
