using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;
using MonitoringKantor.Service;
using MonitoringKantor.Service.Session;
using MonitoringKantor.Service.Agent;
using MonitoringKantor.Service.Configuration;
using MonitoringKantor.Service.IPC;
using MonitoringKantor.Service.IPC.Fakes;
using Microsoft.Extensions.Options;

try
{
    // Configure Serilog from appsettings.json
    Log.Logger = new LoggerConfiguration()
        .ReadFrom.Configuration(new ConfigurationBuilder()
            .SetBasePath(AppDomain.CurrentDomain.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: true, reloadOnChange: true)
            .Build())
        .Enrich.FromLogContext()
        .WriteTo.Console()
        .WriteTo.File(
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logs", "monitor-service-.log"),
            rollingInterval: RollingInterval.Day,
            retainedFileCountLimit: 30,
            outputTemplate: "[{Timestamp:yyyy-MM-dd HH:mm:ss.fff} {Level:u3}] {Message:lj}{NewLine}{Exception}")
        .WriteTo.EventLog("MonitoringKantorService", manageEventSource: true)
        .CreateLogger();

    var builder = Host.CreateApplicationBuilder(args);

    builder.Logging.ClearProviders();
    builder.Logging.AddSerilog(dispose: true);

    // Configuration
    builder.Services.Configure<ServiceOptions>(builder.Configuration.GetSection(ServiceOptions.SectionName));
    builder.Services.Configure<AgentLaunchOptions>(builder.Configuration.GetSection("Service:AgentLaunch"));
    builder.Services.Configure<RestartPolicyOptions>(builder.Configuration.GetSection("Service:RestartPolicy"));
    builder.Services.Configure<WatchdogOptions>(builder.Configuration.GetSection("Service:Watchdog"));

    // Windows Service
    builder.Services.AddWindowsService(options =>
    {
        options.ServiceName = "MonitoringKantorService";
    });

    // Core services
    builder.Services.AddSingleton<ISessionTracker, SessionTracker>();
    builder.Services.AddSingleton<IAgentLauncher, AgentLauncher>();
    builder.Services.AddSingleton<IAgentWatchdog, AgentWatchdog>();
    builder.Services.AddSingleton<IAgentObservationStore, AgentObservationStore>();
    // Gunakan fake pipe server untuk pengujian unit; produksi menggunakan AgentPipeServer.
    // Gunakan fake pipe server default untuk pengujian unit; produksi menggantinya dengan AgentPipeServer.
    builder.Services.AddSingleton<IPipeServer, FakePipeServer>();
    builder.Services.AddHostedService<MonitorWorker>();

    var host = builder.Build();
    await host.RunAsync();
}
catch (Exception ex)
{
    Log.Fatal(ex, "Service terminated unexpectedly");
}
finally
{
    Log.CloseAndFlush();
}

