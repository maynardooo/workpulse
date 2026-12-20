using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Serilog;
using MonitoringKantor.Service;
using MonitoringKantor.Service.Agent;
using MonitoringKantor.Service.Configuration;
using MonitoringKantor.Service.IPC;
using MonitoringKantor.Service.Session;
using MonitoringKantor.Service.Storage;
using MonitoringKantor.Core.Domain;
using MonitoringKantor.Core.Storage;

Console.WriteLine("[DIAG] Program.Main: memulai.");

try
{
    Console.WriteLine("[DIAG] Program.Main: konfigurasi Serilog dimulai.");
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
    Console.WriteLine("[DIAG] Program.Main: Serilog konfigurasi selesai.");

    Console.WriteLine("[DIAG] Program.Main: Host.CreateApplicationBuilder dimulai.");
    var builder = Host.CreateApplicationBuilder(args);
    Console.WriteLine("[DIAG] Program.Main: Host.CreateApplicationBuilder selesai.");

    builder.Logging.ClearProviders();
    builder.Logging.AddSerilog(dispose: true);

    // Configuration (deduplicated)
    builder.Services.Configure<ServiceOptions>(builder.Configuration.GetSection(ServiceOptions.SectionName));
    builder.Services.Configure<AgentLaunchOptions>(builder.Configuration.GetSection("Service:AgentLaunch"));
    builder.Services.Configure<RestartPolicyOptions>(builder.Configuration.GetSection("Service:RestartPolicy"));
    builder.Services.Configure<WatchdogOptions>(builder.Configuration.GetSection("Service:Watchdog"));
    builder.Services.Configure<HeartbeatOptions>(builder.Configuration.GetSection(HeartbeatOptions.SectionName));
    builder.Services.Configure<RetentionOptions>(builder.Configuration.GetSection(RetentionOptions.SectionName));

    // Windows Service
    builder.Services.AddWindowsService(options =>
    {
        options.ServiceName = "MonitoringKantorService";
    });

    // Core services
    builder.Services.AddSingleton<ISessionTracker, SessionTracker>();
    builder.Services.AddSingleton<IAgentLauncher, AgentLauncher>();
    builder.Services.AddSingleton<IAgentWatchdog, AgentWatchdog>();

    // IAgentObservationStore → AgentObservationStore (factory)
    builder.Services.AddSingleton<IAgentObservationStore>(sp =>
    {
        var serviceOptions = sp.GetRequiredService<IOptions<ServiceOptions>>();
        var dataDirectory = serviceOptions.Value.DataDirectory ?? @"C:\ProgramData\MonitoringKantor\Data";
        var context = new DailyReportContext(Environment.MachineName, Environment.UserName, false, null);
        var options = new MonitoringOptions();
        var store = new DailyReportWriter(dataDirectory);
        return new AgentObservationStore(context, options, store);
    });

    // IPipeServer → PipeServerManager (kelola AgentPipeServer per-SID)
    builder.Services.AddSingleton<MonotonicSequenceValidator>();
    builder.Services.AddSingleton<IPipeServer, PipeServerManager>();

    // ReportRetentionService (factory)
    builder.Services.AddSingleton<ReportRetentionService>(sp =>
    {
        var serviceOptions = sp.GetRequiredService<IOptions<ServiceOptions>>();
        var retentionOptions = sp.GetRequiredService<IOptions<RetentionOptions>>();
        var logger = sp.GetRequiredService<ILogger<ReportRetentionService>>();
        string dataDirectory = serviceOptions.Value.DataDirectory ?? @"C:\ProgramData\MonitoringKantor\Data";
        return new ReportRetentionService(dataDirectory, retentionOptions, logger);
    });

    builder.Services.AddHostedService<MonitorWorker>();

    Console.WriteLine("[DIAG] Program.Main: builder.Build() dimulai.");
    var host = builder.Build();
    Console.WriteLine("[DIAG] Program.Main: builder.Build() selesai.");

    Console.WriteLine("[DIAG] Program.Main: host.RunAsync() dimulai.");
    await host.RunAsync();
    Console.WriteLine("[DIAG] Program.Main: host.RunAsync() selesai (kembali).");
}
catch (Exception ex)
{
    Console.WriteLine($"[DIAG] Program.Main: exception tertangkap: {ex}");
    Log.Fatal(ex, "Service terminated unexpectedly");
}
finally
{
    Console.WriteLine("[DIAG] Program.Main: Log.CloseAndFlush() dimulai.");
    Log.CloseAndFlush();
    Console.WriteLine("[DIAG] Program.Main: selesai.");
}

