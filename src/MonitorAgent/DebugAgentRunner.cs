#if DEBUG
using System.ComponentModel;
using MonitoringKantor.Browser;
using MonitoringKantor.Core.Collection;
using MonitoringKantor.Core.Domain;
using MonitoringKantor.Core.Storage;

namespace MonitoringKantor.Agent;

public static class DebugAgentRunner
{
    public static async Task<int> RunAsync(string[] args)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Collector Agen hanya berjalan di Windows.");
        var options = AgentDebugOptions.Parse(args);
        var output = Path.GetFullPath(options.OutputDirectory);
        using var writer = new DailyReportWriter(output);
        var user = Environment.UserName;
        var bootTime = DateTimeOffset.Now - TimeSpan.FromMilliseconds(Environment.TickCount64);
        var coordinator = new MonitoringCoordinator(
            new DailyReportContext(Environment.MachineName, user, options.PrivacyMode, bootTime), options.Monitoring, writer);
        using var cts = new CancellationTokenSource();
        var browserCache = new BrowserStateCache();
        var browserServer = BrowserAgentRuntime.CreateServer(browserCache,
            message => Console.Error.WriteLine($"[browser-ipc] {message}"));
        var browserTask = browserServer.RunAsync(cts.Token);
        var collector = new WindowsMonitoringCollector(browserCache: browserCache);
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        AgentObservation? last = null;
        Console.WriteLine($"Mode debug lokal: {output}. Hentikan dengan Ctrl+C.");
        try
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    try
                    {
                        last = await collector.CaptureAsync(cts.Token).ConfigureAwait(false);
                        await coordinator.ProcessAsync(last, cts.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or IOException or UnauthorizedAccessException)
                    {
                        Console.Error.WriteLine($"Gagal mengumpulkan observasi pada {DateTimeOffset.Now:O}: {ex}");
                        if (options.Once) return 2;
                    }
                    if (options.Once) break;
                    await Task.Delay(TimeSpan.FromSeconds(1), cts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                Console.WriteLine("Penghentian debug diminta; menyimpan snapshot terakhir.");
            }
            if (last is not null)
            {
                var snapshot = coordinator.CreateSnapshot(last.Timestamp);
                await WriteSnapshotAsync(snapshot, output, CancellationToken.None).ConfigureAwait(false);
            }
            return 0;
        }
        finally
        {
            cts.Cancel();
            await browserTask.ConfigureAwait(false);
        }
    }

    private static async Task WriteSnapshotAsync(MonitoringSnapshot snapshot, string output, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(output);
        var path = Path.Combine(output, $"snapshot-{snapshot.CapturedAt:yyyyMMdd-HHmmss}.json");
        var temp = path + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temp, DailyReportSerializer.SerializeSnapshot(snapshot), cancellationToken).ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (File.Exists(temp)) File.Delete(temp);
            throw new IOException($"Gagal menulis snapshot debug ke '{path}'.", ex);
        }
    }
}
#endif
