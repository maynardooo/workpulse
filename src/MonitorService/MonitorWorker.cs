using Microsoft.Extensions.Hosting;

namespace MonitoringKantor.Service;

/// <summary>
/// STUB worker service. Belum ada logika — hanya kerangka agar solution bisa di-build.
/// </summary>
public sealed class MonitorWorker : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // TODO (Milestone 4): loop utama service.
        //   - Tangkap event sesi Windows (OnSessionChange: logon/logoff/lock/unlock).
        //   - Luncurkan MonitorAgent di sesi pegawai yang login; nyalakan lagi bila dimatikan.
        //   - Dengarkan Named Pipe dari Agen; gabungkan data; tulis JSON harian.
        //   - Heartbeat: deteksi bila Agen hang (tidak ada tanda hidup).
        await Task.Delay(Timeout.Infinite, stoppingToken);
    }
}
