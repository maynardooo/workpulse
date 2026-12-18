using MonitoringKantor.Core.Domain;

namespace MonitoringKantor.Core.Storage;

public interface IDailyReportStore
{
    Task WriteAsync(DailyActivityReport report, CancellationToken cancellationToken);
}
