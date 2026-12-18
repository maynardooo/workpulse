using MonitoringKantor.Core.Domain;

namespace MonitoringKantor.Core.Collection;

public interface IMonitoringCollector
{
    ValueTask<AgentObservation> CaptureAsync(CancellationToken cancellationToken);
}

public interface IClock
{
    DateTimeOffset Now { get; }
}

public sealed class SystemClock : IClock
{
    public DateTimeOffset Now => DateTimeOffset.Now;
}
