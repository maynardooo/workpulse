using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using MonitoringKantor.Agent;
using MonitoringKantor.Agent.Ipc;
using MonitoringKantor.Browser;
using MonitoringKantor.Core.Collection;
using MonitoringKantor.Core.Domain;
using Serilog;
using Serilog.Events;

// Produksi akan mengirim observasi ke Service melalui Named Pipe (Tugas 6).
// Penulisan JSON lokal hanya tersedia sebagai mode uji opt-in pada build Debug.
#if DEBUG
if (AgentDebugOptions.IsRequested(args))
{
    try { return await DebugAgentRunner.RunAsync(args); }
    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or PlatformNotSupportedException)
    {
        Log.Fatal(ex, "MonitorAgent debug gagal: {Message}", ex.Message);
        return 2;
    }
}
#endif

if (args.Length > 0)
{
    Log.Error("Argumen tidak dikenal. Mode --debug-output hanya tersedia pada build Debug.");
    return 2;
}

if (!OperatingSystem.IsWindows())
{
    Log.Error("MonitorAgent hanya berjalan pada Windows.");
    return 2;
}

// Konfigurasi Serilog file logging untuk Agen (console output hilang saat
// proses diluncurkan oleh Service via CreateProcessAsUser tanpa redirect stdio).
var logDirectory = @"C:\ProgramData\MonitoringKantor\Logs\Agent";
try { Directory.CreateDirectory(logDirectory); }
catch (Exception ex) { Console.Error.WriteLine($"Gagal membuat direktori log Agent: {ex.Message}"); }

Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .MinimumLevel.Override("Microsoft", Serilog.Events.LogEventLevel.Warning)
    .MinimumLevel.Override("System", Serilog.Events.LogEventLevel.Warning)
    .Enrich.FromLogContext()
    .WriteTo.File(
        Path.Combine(logDirectory, "agent-.log"),
        rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: 30,
        outputTemplate: "[{Timestamp:yyyy-MM-dd HH:mm:ss.fff} {Level:u3}] {Message:lj}{NewLine}{Exception}")
    .CreateLogger();

Log.Information("MonitorAgent memulai (SessionId={SessionId}, User={UserName})",
    Process.GetCurrentProcess().SessionId, Environment.UserName);

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

try
{
    var cache = new BrowserStateCache();

    // Browser pipe server: menerima snapshot dari ekstensi browser via Native Host.
    var browserServer = BrowserAgentRuntime.CreateServer(cache,
        message => Log.Debug("[browser-ipc] {Message}", message));

    // Service pipe client: mengirim observasi ke Windows Service via Named Pipe.
    var pipeClient = new ServicePipeClient(
        message => Log.Information("[service-pipe] {Message}", message));

    // Collector: mengumpulkan observasi aktivitas lokal (foreground window, idle, meeting).
    var collector = new WindowsMonitoringCollector(browserCache: cache);

    Log.Information("MonitorAgent: memulai loop pengiriman observasi ke Service.");

    // Jalankan browser pipe server dan loop pengiriman observasi secara concurrent.
    var browserTask = browserServer.RunAsync(cts.Token);
    var observationTask = ObservationLoopAsync(collector, pipeClient, cts.Token);

    var completed = await Task.WhenAny(browserTask, observationTask).ConfigureAwait(false);
    cts.Cancel();
    try { await Task.WhenAll(browserTask, observationTask).ConfigureAwait(false); }
    catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
    if (completed.IsFaulted) await completed.ConfigureAwait(false);

    Log.Information("MonitorAgent berhenti normal.");
    return 0;
}
catch (OperationCanceledException) when (cts.IsCancellationRequested)
{
    Log.Information("MonitorAgent berhenti normal.");
    return 0;
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
{
    Log.Error(ex, "MonitorAgent gagal menjalankan receiver browser.");
    return 2;
}
finally
{
    Log.CloseAndFlush();
}

/// <summary>
/// Loop pengumpulan dan pengiriman observasi ke Service. Menangkap observasi
/// setiap detik dan mengirim melalui ServicePipeClient. Gagal kirim tidak
/// membatalkan loop; client akan mencoba reconnect otomatis di sisi internal.
/// </summary>
static async Task ObservationLoopAsync(IMonitoringCollector collector, ServicePipeClient client,
    CancellationToken cancellationToken)
{
    // Pastikan koneksi ke Service terlebih dahulu (handshake hello).
    Log.Information("ObservationLoop: mencoba koneksi ke Service pipe.");
    await client.ConnectAsync(cancellationToken).ConfigureAwait(false);
    Log.Information("ObservationLoop: terhubung ke Service pipe, memulai pengiriman observasi.");

    while (!cancellationToken.IsCancellationRequested)
    {
        try
        {
            var observation = await collector.CaptureAsync(cancellationToken).ConfigureAwait(false);
            Log.Information("ObservationLoop: hasil CaptureAsync App={App}, IdleFor={IdleFor}, MeetingSource={MeetingSource}",
                observation.App, observation.IdleFor, observation.MeetingSource ?? "(none)");
            await client.SendObservationAsync(observation, cancellationToken).ConfigureAwait(false);
            Log.Information("ObservationLoop: observasi terkirim ke Service, App={App}, Timestamp={Timestamp:O}",
                observation.App, observation.Timestamp);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Log.Information("ObservationLoop: pembatalan diminta, keluar.");
            break;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or IOException
                                    or UnauthorizedAccessException)
        {
            Log.Error(ex, "ObservationLoop: gagal mengumpulkan/mengirim observasi.");
        }

        if (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
        }
    }
}

