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
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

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

    // IPipeServer → AgentPipeServer (factory)
    builder.Services.AddSingleton<IPipeServer>(sp =>
    {
        var serviceOptions = sp.GetRequiredService<IOptions<ServiceOptions>>();
        var logger = sp.GetRequiredService<ILogger<AgentPipeServer>>();
        var store = sp.GetRequiredService<IAgentObservationStore>();
        string pipeName = "MonitoringKantor.Agent.Default";
        var jsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            PropertyNameCaseInsensitive = true,
            Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) }
        };
        Func<Stream, CancellationToken, Task> handler = async (stream, ct) =>
        {
            using var reader = new StreamReader(stream);
            while (!ct.IsCancellationRequested)
            {
                string? line;
                try
                {
                    line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                if (line is null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;
                AgentObservation? observation;
                try
                {
                    observation = JsonSerializer.Deserialize<AgentObservation>(line, jsonOptions);
                }
                catch (JsonException ex)
                {
                    logger.LogWarning(ex, "Gagal mendeserialisasi observasi dari pipe: {Line}", line);
                    continue;
                }
                if (observation is not null)
                {
                    try
                    {
                        await store.ProcessAsync(observation, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "Gagal memproses observasi dari pipe");
                    }
                }
            }
        };
        return new AgentPipeServer(pipeName, serviceOptions, logger, handler);
    });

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

