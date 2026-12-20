using System.Runtime.Versioning;
using Microsoft.Extensions.DependencyInjection;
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
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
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
        // SessionTracker dan AgentPipeServer memakai Win32 API (user32.dll);
        // uji DI hanya pada Windows.
        if (!OperatingSystem.IsWindows()) return;

        var services = new ServiceCollection();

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

        // IPipeServer → AgentPipeServer (factory, mirip Program.cs)
        services.AddSingleton<IPipeServer>(sp =>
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
                    var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                    if (line is null) break;
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    var observation = JsonSerializer.Deserialize<AgentObservation>(line, jsonOptions);
                    if (observation is not null)
                    {
                        await store.ProcessAsync(observation, ct).ConfigureAwait(false);
                    }
                }
            };
            return new AgentPipeServer(pipeName, serviceOptions, logger, handler);
        });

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

        // Harus bisa resolve MonitorWorker dengan semua dependensi terdaftar di DI
        var worker = provider.GetRequiredService<MonitorWorker>();
        Assert.NotNull(worker);
    }
}