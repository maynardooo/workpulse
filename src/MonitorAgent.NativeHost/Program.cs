using System.Security.Principal;
using MonitoringKantor.NativeHost;

if (!OperatingSystem.IsWindows())
{
    Console.Error.WriteLine("MonitorAgent.NativeHost hanya berjalan pada Windows.");
    return 2;
}
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
try
{
    var sid = WindowsIdentity.GetCurrent().User?.Value ??
        throw new InvalidOperationException("SID pengguna native host tidak tersedia.");
    var relay = new NativeHostRelay(Console.OpenStandardInput(), Console.OpenStandardOutput(),
        MonitoringKantor.Browser.BrowserPipeNames.ForUserSid(sid),
        message => Console.Error.WriteLine($"[monitoring-kantor] {message}"));
    await relay.RunAsync(cts.Token);
    return 0;
}
catch (OperationCanceledException) when (cts.IsCancellationRequested) { return 0; }
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or MonitoringKantor.Browser.BrowserProtocolException)
{
    Console.Error.WriteLine($"[monitoring-kantor] Native host gagal: {ex.Message}");
    return 2;
}
