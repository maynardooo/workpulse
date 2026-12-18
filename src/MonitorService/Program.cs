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

