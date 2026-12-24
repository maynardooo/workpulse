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
using WorkPulse.Core.Collection;
using WorkPulse.Core.Storage;


try
{
    Log.Logger = new LoggerConfiguration()
        .MinimumLevel.Information()
        .MinimumLevel.Override("Microsoft", Serilog.Events.LogEventLevel.Warning)
        .MinimumLevel.Override("System", Serilog.Events.LogEventLevel.Warning)
        .Enrich.FromLogContext()
        .WriteTo.Console()
        .WriteTo.File(
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logs", "workpulse-service-.log"),
            rollingInterval: Serilog.RollingInterval.Day,
            retainedFileCountLimit: 30,
            outputTemplate: "[{Timestamp:yyyy-MM-dd HH:mm:ss.fff} {Level:u3}] {Message:lj}{NewLine}{Exception}")
        .CreateLogger();

    var builder = Host.CreateApplicationBuilder(args);

    builder.Logging.ClearProviders();
    builder.Logging.AddSerilog(dispose: true);

    builder.Services.Configure<ServiceOptions>(builder.Configuration.GetSection(ServiceOptions.SectionName));
    builder.Services.Configure<AgentLaunchOptions>(builder.Configuration.GetSection("Service:AgentLaunch"));
    builder.Services.Configure<RestartPolicyOptions>(builder.Configuration.GetSection("Service:RestartPolicy"));
    builder.Services.Configure<WatchdogOptions>(builder.Configuration.GetSection("Service:Watchdog"));
    builder.Services.Configure<HeartbeatOptions>(builder.Configuration.GetSection(HeartbeatOptions.SectionName));

    builder.Services.AddWindowsService(options =>
    {
        options.ServiceName = "WorkPulseService";
    });

    // Aplikasi ini khusus Windows; tipe di bawah hanya tersedia di Windows.
#pragma warning disable CA1416
    builder.Services.AddSingleton<ISessionTracker, SessionTracker>();
    builder.Services.AddSingleton<IAgentLauncher, AgentLauncher>();
#pragma warning restore CA1416
    builder.Services.AddSingleton<IAgentWatchdog, AgentWatchdog>();

    builder.Services.AddSingleton<IClock, SystemClock>();
    builder.Services.AddSingleton<IJsonLStateWriter>(sp =>
    {
        var serviceOptions = sp.GetRequiredService<IOptions<ServiceOptions>>();
        var dataDirectory = serviceOptions.Value.DataDirectory ?? @"C:\ProgramData\WorkPulse\Data\";
        return new JsonLStateWriter(dataDirectory);
    });
    builder.Services.AddSingleton<StateMachine>();
    builder.Services.AddSingleton<IStateTransitionHandler>(sp => sp.GetRequiredService<StateMachine>());
    // Aplikasi ini khusus Windows; tipe di bawah hanya tersedia di Windows.
#pragma warning disable CA1416
    builder.Services.AddSingleton<ShutdownEventLogFallback>();
#pragma warning restore CA1416

    builder.Services.AddSingleton<MonotonicSequenceValidator>();
    // Aplikasi ini khusus Windows; tipe di bawah hanya tersedia di Windows.
#pragma warning disable CA1416
    builder.Services.AddSingleton<IPipeServer, PipeServerManager>();
#pragma warning restore CA1416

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