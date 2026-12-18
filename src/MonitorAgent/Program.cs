using MonitoringKantor.Agent;
using MonitoringKantor.Browser;

// Produksi akan mengirim observasi ke Service melalui Named Pipe pada Tugas 6.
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
Console.WriteLine("MonitorAgent: receiver browser aktif; pengiriman observasi ke Service menunggu Tugas 6.");
Console.WriteLine("Tekan Ctrl+C untuk berhenti.");
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
try
{
    var cache = new BrowserStateCache();
    var server = BrowserAgentRuntime.CreateServer(cache,
        message => Console.Error.WriteLine($"[browser-ipc] {message}"));
    await server.RunAsync(cts.Token);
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

