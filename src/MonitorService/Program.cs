using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MonitoringKantor.Service;

// STUB — Milestone 1 (Scaffolding).
// Logika penuh dikerjakan di Milestone 4 (Tugas 4, 5, dan 7 rencana):
//   - mencatat event sesi Windows (login/logout/lock/unlock),
//   - menyalakan & mengawasi MonitorAgent di sesi pegawai,
//   - menerima data Agen via Named Pipe dan menulis JSON harian ke folder admin-only.

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddWindowsService(options =>
{
    options.ServiceName = "MonitoringKantorService";
});

builder.Services.AddHostedService<MonitorWorker>();

var host = builder.Build();
await host.RunAsync();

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
