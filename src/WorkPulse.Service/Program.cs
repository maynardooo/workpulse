using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Serilog;
using WorkPulse.Service;
using WorkPulse.Service.Agent;
using WorkPulse.Service.Configuration;
using WorkPulse.Service.IPC;
using WorkPulse.Service.LiveState;
using WorkPulse.Service.Session;
using WorkPulse.Service.Uploader;
using WorkPulse.Service.Update;
using WorkPulse.Core.Collection;
using WorkPulse.Core.Privacy;
using WorkPulse.Core.Storage;


// Verb enroll (dua mode):
//   WorkPulseService.exe enroll --server-url <url> --client-id <id> --token <token>
//   WorkPulseService.exe enroll --server-url <url> --pc-name <nama> --code <6 digit>
// (dijalankan admin sekali saat instalasi; menulis token DPAPI + mengaktifkan uploader)
if (args.Length > 0 && string.Equals(args[0], "enroll", StringComparison.OrdinalIgnoreCase))
{
    Environment.Exit(RunEnroll(args));
}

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
    builder.Services.Configure<UploaderOptions>(builder.Configuration.GetSection(UploaderOptions.SectionName));
    builder.Services.Configure<LiveStateOptions>(builder.Configuration.GetSection(LiveStateOptions.SectionName));
    builder.Services.Configure<DiscoveryOptions>(builder.Configuration.GetSection(DiscoveryOptions.SectionName));
    builder.Services.Configure<UpdateOptions>(builder.Configuration.GetSection(UpdateOptions.SectionName));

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
    // Fase 5.1: SATU instance filter pengecualian — dipakai StateMachine
    // (penegakan) dan LiveStateReporter (pembaruan dari server).
    builder.Services.AddSingleton<ExclusionFilter>();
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

    // Uploader (DPAPI hanya tersedia di Windows — pendaftarannya di bawah
    // mengikuti pola #pragma yang sama seperti tipe Windows-only lain).
#pragma warning disable CA1416
    builder.Services.AddSingleton<ITokenProtector, DpapiTokenProtector>();
#pragma warning restore CA1416
    builder.Services.AddSingleton<ITokenStore>(sp =>
    {
        var uploaderOptions = sp.GetRequiredService<IOptions<UploaderOptions>>();
        return new FileTokenStore(
            uploaderOptions.Value.ResolveTokenFile(),
            sp.GetRequiredService<ITokenProtector>());
    });
    builder.Services.AddSingleton(sp =>
    {
        var uploaderOptions = sp.GetRequiredService<IOptions<UploaderOptions>>();
        return new UploadCursorStore(uploaderOptions.Value.ResolveCursorFile());
    });
    builder.Services.AddSingleton<JsonlTailReader>();
    builder.Services.AddSingleton(sp => new HttpClient { Timeout = TimeSpan.FromSeconds(30) });
    builder.Services.AddSingleton<WorkPulseUploader>(sp =>
    {
        var uploaderOptions = sp.GetRequiredService<IOptions<UploaderOptions>>().Value;
        var serviceOptions = sp.GetRequiredService<IOptions<ServiceOptions>>().Value;
        return new WorkPulseUploader(
            uploaderOptions,
            serviceOptions.DataDirectory,
            sp.GetRequiredService<ITokenStore>(),
            sp.GetRequiredService<HttpClient>(),
            sp.GetRequiredService<UploadCursorStore>(),
            sp.GetRequiredService<JsonlTailReader>(),
            sp.GetRequiredService<ILogger<WorkPulseUploader>>());
    });

    builder.Services.AddSingleton(sp =>
    {
        var discoveryOptions = sp.GetRequiredService<IOptions<DiscoveryOptions>>();
        return new ClientIdentityStore(discoveryOptions.Value.ResolveIdentityFile());
    });
    builder.Services.AddSingleton<ISystemTimeSetter, WindowsSystemTimeSetter>();
    builder.Services.AddSingleton<LiveStateReporter>();
    builder.Services.AddSingleton<DiscoveryAnnouncer>();

    // Update Agent dari server (Fase 3.3): ClientUpdateService berlangganan
    // event UpdateAvailable dari LiveStateReporter di konstruktornya;
    // UpdateWorker menguras antrean penanda tiap CheckIntervalSeconds.
    builder.Services.AddSingleton(sp => new ClientUpdateService(
        sp.GetRequiredService<IOptions<UpdateOptions>>(),
        sp.GetRequiredService<IOptions<ServiceOptions>>(),
        sp.GetRequiredService<IOptions<UploaderOptions>>(),
        sp.GetRequiredService<ITokenStore>(),
        sp.GetRequiredService<IAgentLauncher>(),
        sp.GetRequiredService<IAgentWatchdog>(),
        sp.GetRequiredService<ISessionTracker>(),
        sp.GetRequiredService<ILogger<ClientUpdateService>>(),
        sp.GetRequiredService<LiveStateReporter>()));

    builder.Services.AddHostedService<WorkPulseWorker>();
    builder.Services.AddHostedService<UploaderWorker>();
    builder.Services.AddHostedService<LiveStateWorker>();
    builder.Services.AddHostedService<DiscoveryWorker>();
    builder.Services.AddHostedService<UpdateWorker>();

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

static int RunEnroll(string[] args)
{
    string? GetArg(string name)
    {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    var serverUrl = GetArg("--server-url");
    var clientId = GetArg("--client-id");
    var token = GetArg("--token");
    var pcName = GetArg("--pc-name");
    var code = GetArg("--code");
    var authDir = GetArg("--auth-dir") ?? @"C:\ProgramData\WorkPulse\Auth\";
    var appsettingsPath = GetArg("--appsettings")
        ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "appsettings.json");

    // Mode kode pairing: tukar kode 6 digit dengan kredensial panjang.
    if (!string.IsNullOrWhiteSpace(code))
    {
        if (string.IsNullOrWhiteSpace(serverUrl)
            || string.IsNullOrWhiteSpace(pcName))
        {
            Console.WriteLine("Penggunaan: WorkPulseService.exe enroll --server-url <url> --pc-name <nama> --code <6 digit> [--auth-dir <dir>] [--appsettings <path>]");
            return 1;
        }

        if (!OperatingSystem.IsWindows())
        {
            Console.WriteLine("Enrollment butuh DPAPI (Windows saja).");
            return 2;
        }

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            var hasil = PairingEnrollment.EnrollWithCodeAsync(
                serverUrl, pcName, code, authDir, appsettingsPath,
                new DpapiTokenProtector(), http).GetAwaiter().GetResult();
            Console.WriteLine($"PC {pcName} terdaftar (client {hasil.ClientId:D}). Restart Service untuk mengaktifkan uploader.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Pendaftaran gagal: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }

    if (string.IsNullOrWhiteSpace(serverUrl)
        || string.IsNullOrWhiteSpace(clientId)
        || string.IsNullOrWhiteSpace(token))
    {
        Console.WriteLine("Penggunaan: WorkPulseService.exe enroll --server-url <url> --client-id <id> --token <token> [--auth-dir <dir>] [--appsettings <path>]");
        Console.WriteLine("   atau: WorkPulseService.exe enroll --server-url <url> --pc-name <nama> --code <6 digit> [--auth-dir <dir>] [--appsettings <path>]");
        return 1;
    }

    if (!OperatingSystem.IsWindows())
    {
        Console.WriteLine("Enrollment butuh DPAPI (Windows saja).");
        return 2;
    }

    try
    {
        UploaderEnrollment.Enroll(
            new EnrollRequest(serverUrl, clientId, token, authDir, appsettingsPath),
            new DpapiTokenProtector());
        Console.WriteLine($"Client {clientId} terdaftar. Restart Service untuk mengaktifkan uploader.");
        return 0;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"Pendaftaran gagal: {ex.GetType().Name}: {ex.Message}");
        return 1;
    }
}
