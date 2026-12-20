using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Serilog;
using WorkPulse.Service;
using WorkPulse.Service.Agent;
using WorkPulse.Service.Configuration;
using WorkPulse.Service.IPC;
using WorkPulse.Service.Session;
using WorkPulse.Service.Storage;
using WorkPulse.Service.IPC;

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
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logs", "workpulse-service-.log"),
            rollingInterval: RollingInterval.Day,
            retainedFileCountLimit: 30,
            outputTemplate: "[{Timestamp:yyyy-MM-dd HH:mm:ss.fff} {Level:u3}] {Message:lj}{NewLine}{Exception}")
        .WriteTo.EventLog("WorkPulseService", manageEventSource: true)
        .CreateLogger();

    var builder = Host.CreateApplicationBuilder(args);

    builder.Logging.ClearProviders();
    builder.Logging.AddSerilog(dispose: true);

    // Configuration
    builder.Services.Configure<ServiceOptions>(builder.Configuration.GetSection(ServiceOptions.SectionName));
    builder.Services.Configure<AgentLaunchOptions>(builder.Configuration.GetSection("Service:AgentLaunch"));
    builder.Services.Configure<RestartPolicyOptions>(builder.Configuration.GetSection("Service:RestartPolicy"));
    builder.Services.Configure<WatchdogOptions>(builder.Configuration.GetSection("Service:Watchdog"));
    builder.Services.Configure<HeartbeatOptions>(builder.Configuration.GetSection(HeartbeatOptions.SectionName));
    builder.Services.Configure<RetentionOptions>(builder.Configuration.GetSection(RetentionOptions.SectionName));

    // Windows Service
    builder.Services.AddWindowsService(options =>
    {
        options.ServiceName = "WorkPulseService";
    });

    // Core services
    builder.Services.AddSingleton<ISessionTracker, SessionTracker>();
    builder.Services.AddSingleton<IAgentLauncher, AgentLauncher>();
    builder.Services.AddSingleton<IAgentWatchdog, AgentWatchdog>();

    // StateMachine + JsonLStateWriter (v2: state-transition logging)
    builder.Services.AddSingleton<IClock, SystemClock>();
    builder.Services.AddSingleton<IJsonLStateWriter>(sp =>
    {
        var serviceOptions = sp.GetRequiredService<IOptions<ServiceOptions>>();
        var dataDirectory = serviceOptions.Value.DataDirectory ?? @"C:\ProgramData\WorkPulse\Data\";
        return new JsonLStateWriter(dataDirectory);
    });
    builder.Services.AddSingleton<StateMachine>();
    builder.Services.AddSingleton<IStateTransitionHandler>(sp => sp.GetRequiredService<StateMachine>());

    // IPipeServer → PipeServerManager (kelola AgentPipeServer per-SID)
    builder.Services.AddSingleton<MonotonicSequenceValidator>();
    builder.Services.AddSingleton<IPipeServer, PipeServerManager>();

    // ReportRetentionService
    builder.Services.AddSingleton<ReportRetentionService>(sp =>
    {
        var serviceOptions = sp.GetRequiredService<IOptions<ServiceOptions>>();
        var retentionOptions = sp.GetRequiredService<IOptions<RetentionOptions>>();
        var logger = sp.GetRequiredService<ILogger<ReportRetentionService>>();
        string dataDirectory = serviceOptions.Value.DataDirectory ?? @"C:\ProgramData\WorkPulse\Data\";
        return new ReportRetentionService(dataDirectory, retentionOptions, logger);
    });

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