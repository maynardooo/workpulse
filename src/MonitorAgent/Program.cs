using MonitoringKantor.Agent;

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

Console.WriteLine("MonitorAgent: collector produksi menunggu integrasi Named Pipe Tugas 6.");
Console.WriteLine("Tekan Ctrl+C untuk berhenti.");
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
try { await Task.Delay(Timeout.Infinite, cts.Token); }
catch (OperationCanceledException) when (cts.IsCancellationRequested)
{
    Console.WriteLine("MonitorAgent berhenti normal.");
}
return 0;

