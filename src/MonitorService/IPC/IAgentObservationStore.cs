using MonitoringKantor.Core.Domain;
using MonitoringKantor.Core.Storage;

namespace MonitoringKantor.Service.IPC;

/// <summary>
/// Menangani pengolahan <see cref="AgentObservation"/> yang diterima dari Agen
/// melalui Named Pipe, memakai agregasi yang sudah ada di Core
/// (<see cref="MonitoringKantor.Core.Collection.MonitoringCoordinator"/> dan
/// <see cref="IDailyReportStore"/>). Tidak menggantikan aggregator/store yang ada.
/// </summary>
public interface IAgentObservationStore : IDisposable, IAsyncDisposable
{
    /// <summary>
    /// Memproses satu observasi dari Agen. Implementasi bertanggung jawab untuk
    /// menyalurkan ke <see cref="MonitoringKantor.Core.Collection.MonitoringCoordinator.ProcessAsync"/>
    /// dan menangani rollover/penulisan laporan harian.
    /// </summary>
    Task ProcessAsync(AgentObservation observation, CancellationToken cancellationToken = default);
}
