using System.Linq;
using System.Runtime.Versioning;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MonitoringKantor.Service;
using MonitoringKantor.Service.Agent;
using MonitoringKantor.Service.Configuration;
using MonitoringKantor.Service.IPC;
using MonitoringKantor.Service.Session;
using MonitoringKantor.Service.Storage;
using MonitoringKantor.Core.Domain;
using MonitoringKantor.Core.Storage;
using Xunit;

namespace MonitoringKantor.Service.Tests;

/// <summary>
/// Smoke test DI: membangun ServiceCollection dengan registrasi yang sama persis
/// seperti Program.cs dan me-resolve <see cref="MonitorWorker"/>.
/// Test gagal sebelum perbaikan DI dan lulus sesudahnya.
/// </summary>
public sealed class DiSmokeTest
{
    [Fact]
    [SupportedOSPlatform("windows")]
    public void ResolveMonitorWorker_Sukses()
    {
        // SessionTracker dan PipeServerManager memakai Win32 API (user32.dll);
        // uji DI hanya pada Windows.
        if (!OperatingSystem.IsWindows()) return;

        var services = new ServiceCollection();

        // Logging: Program.cs mendapat ILogger<T>/ILoggerFactory dari Host,
        // tapi test ini memakai ServiceCollection kosong, jadi daftarkan sendiri.
        // Tanpa ini, konstruksi SessionTracker/AgentLauncher/dll gagal karena
        // ILogger<T> tidak terdaftar.
        services.AddLogging();

        // Konfigurasi (mirip Program.cs, tanpa duplikasi Configure)
        services.Configure<ServiceOptions>(_ => { });
        services.Configure<AgentLaunchOptions>(_ => { });
        services.Configure<RestartPolicyOptions>(_ => { });
        services.Configure<WatchdogOptions>(_ => { });
        services.Configure<HeartbeatOptions>(_ => { });
        services.Configure<RetentionOptions>(_ => { });

        // Core services (mirip Program.cs)
        services.AddSingleton<ISessionTracker, SessionTracker>();
        services.AddSingleton<IAgentLauncher, AgentLauncher>();
        services.AddSingleton<IAgentWatchdog, AgentWatchdog>();

        // MonotonicSequenceValidator (mirip Program.cs)
        services.AddSingleton<MonotonicSequenceValidator>();

        // IAgentObservationStore → AgentObservationStore (factory, mirip Program.cs)
        services.AddSingleton<IAgentObservationStore>(sp =>
        {
            var serviceOptions = sp.GetRequiredService<IOptions<ServiceOptions>>();
            var dataDirectory = serviceOptions.Value.DataDirectory ?? @"C:\ProgramData\MonitoringKantor\Data";
            var context = new DailyReportContext(Environment.MachineName, Environment.UserName, false, null);
            var options = new MonitoringOptions();
            var store = new DailyReportWriter(dataDirectory);
            return new AgentObservationStore(context, options, store);
        });

        // IPipeServer → PipeServerManager (mirip Program.cs, kelola AgentPipeServer per-SID)
        services.AddSingleton<IPipeServer, PipeServerManager>();

        // ReportRetentionService (factory, mirip Program.cs)
        services.AddSingleton<ReportRetentionService>(sp =>
        {
            var serviceOptions = sp.GetRequiredService<IOptions<ServiceOptions>>();
            var retentionOptions = sp.GetRequiredService<IOptions<RetentionOptions>>();
            var logger = sp.GetRequiredService<ILogger<ReportRetentionService>>();
            string dataDirectory = serviceOptions.Value.DataDirectory ?? @"C:\ProgramData\MonitoringKantor\Data";
            return new ReportRetentionService(dataDirectory, retentionOptions, logger);
        });

        services.AddHostedService<MonitorWorker>();

        var provider = services.BuildServiceProvider();

        // Harus bisa resolve MonitorWorker dengan semua dependensi terdaftar di DI.
        // AddHostedService<T> hanya mendaftarkan T sebagai IHostedService, bukan sebagai
        // dirinya sendiri, jadi GetRequiredService<MonitorWorker>() selalu gagal.
        // Host me-resolve hosted service lewat IHostedService, jadi test ini pun begitu.
        var hosted = provider.GetServices<IHostedService>().OfType<MonitorWorker>().ToList();
        Assert.Single(hosted);
        Assert.NotNull(hosted[0]);
    }
}