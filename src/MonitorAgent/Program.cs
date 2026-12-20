using System.ComponentModel;
using System.Runtime.InteropServices;
using MonitoringKantor.Agent;
using MonitoringKantor.Agent.Ipc;
using MonitoringKantor.Browser;
using MonitoringKantor.Core.Collection;
using MonitoringKantor.Core.Domain;

// Produksi akan mengirim observasi ke Service melalui Named Pipe (Tugas 6).
// Penulisan JSON lokal hanya tersedia sebagai mode uji opt-in pada build Debug.
#if DEBUG
if (AgentDebugOptions.IsRequested(args))
{
    try { return await DebugAgentRunner.RunAsync(args); }
    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or PlatformNotSupportedException)
    {
        Console.Error.WriteLine($"MonitorAgent debug gagal: {ex.Message}");
        return 2;
    }
}
#endif

if (args.Length > 0)
{
    Console.Error.WriteLine("Argumen tidak dikenal. Mode --debug-output hanya tersedia pada build Debug.");
    return 2;
}

if (!OperatingSystem.IsWindows())
{
    Console.Error.WriteLine("MonitorAgent hanya berjalan pada Windows.");
    return 2;
}

Console.WriteLine("MonitorAgent: receiver browser aktif; pengiriman observasi ke Service melalui Named Pipe.");
Console.WriteLine("Tekan Ctrl+C untuk berhenti.");
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

try
{
    var cache = new BrowserStateCache();

    // Browser pipe server: menerima snapshot dari ekstensi browser via Native Host.
    var browserServer = BrowserAgentRuntime.CreateServer(cache,
        message => Console.Error.WriteLine($"[browser-ipc] {message}"));

    // Service pipe client: mengirim observasi ke Windows Service via Named Pipe.
    var pipeClient = new ServicePipeClient(
        message => Console.Error.WriteLine($"[service-pipe] {message}"));

    // Collector: mengumpulkan observasi aktivitas lokal (foreground window, idle, meeting).
    var collector = new WindowsMonitoringCollector(browserCache: cache);

    // Jalankan browser pipe server dan loop pengiriman observasi secara concurrent.
    var browserTask = browserServer.RunAsync(cts.Token);
    var observationTask = ObservationLoopAsync(collector, pipeClient, cts.Token);

    var completed = await Task.WhenAny(browserTask, observationTask).ConfigureAwait(false);
    cts.Cancel();
    try { await Task.WhenAll(browserTask, observationTask).ConfigureAwait(false); }
    catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
    if (completed.IsFaulted) await completed.ConfigureAwait(false);

    Console.WriteLine("MonitorAgent berhenti normal.");
    return 0;
}
catch (OperationCanceledException) when (cts.IsCancellationRequested)
{
    Console.WriteLine("MonitorAgent berhenti normal.");
    return 0;
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
{
    Console.Error.WriteLine($"MonitorAgent gagal menjalankan receiver browser: {ex.Message}");
    return 2;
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
    await client.ConnectAsync(cancellationToken).ConfigureAwait(false);

    while (!cancellationToken.IsCancellationRequested)
    {
        try
        {
            var observation = await collector.CaptureAsync(cancellationToken).ConfigureAwait(false);
            await client.SendObservationAsync(observation, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            break;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or IOException
                                    or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Gagal mengumpulkan/mengirim observasi: {ex.Message}");
        }

        if (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
        }
    }
}

