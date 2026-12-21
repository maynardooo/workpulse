using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using WorkPulse.Agent;
using WorkPulse.Agent.Ipc;
using WorkPulse.Core.Collection;
using WorkPulse.Core.Domain;
using Serilog;
using Serilog.Events;

// Bootstrap Serilog SelfLog FIRST for debugging silent failures
Serilog.Debugging.SelfLog.Enable(msg =>
{
    var debugPath = Path.Combine(Path.GetTempPath(), "workpulse-serilog-selflog.txt");
    File.AppendAllText(debugPath, $"[{DateTime.Now:O}] {msg}{Environment.NewLine}");
});

var logDirectory = @"C:\ProgramData\WorkPulse\Logs\Agent";
try { Directory.CreateDirectory(logDirectory); }
catch (Exception ex) { Console.Error.WriteLine($"Gagal membuat direktori log Agent: {ex.Message}"); }

try
{
    Log.Logger = new LoggerConfiguration()
        .MinimumLevel.Information()
        .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
        .MinimumLevel.Override("System", LogEventLevel.Warning)
        .Enrich.FromLogContext()
        .WriteTo.File(
            Path.Combine(logDirectory, "agent-.log"),
            rollingInterval: RollingInterval.Day,
            retainedFileCountLimit: 30,
            shared: true, // Allow multiple Agent instances (Service-launched and manual) to write to same log file
            outputTemplate: "[{Timestamp:yyyy-MM-dd HH:mm:ss.fff} {Level:u3}] {Message:lj}{NewLine}{Exception}")
        .CreateLogger();
}
catch (Exception ex)
    {
        Console.Error.WriteLine($"Gagal menginisialisasi Serilog: {ex.Message}");
        // Create fallback file logger to temp directory
        var fallbackLog = Path.Combine(Path.GetTempPath(), "workpulse-agent-fallback.log");
        var fallbackDir = Path.GetDirectoryName(fallbackLog) ?? Path.GetTempPath();
        try { Directory.CreateDirectory(fallbackDir); } catch { }
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.File(fallbackLog, shared: true)
            .CreateLogger();
        Log.Error("Fallback logger activated: {Message}", ex.Message);
    }

Log.Information("WorkPulse Agent memulai (SessionId={SessionId}, User={UserName})",
    Process.GetCurrentProcess().SessionId, Environment.UserName);

if (!OperatingSystem.IsWindows())
{
    Log.Error("WorkPulse Agent hanya berjalan pada Windows.");
    Log.CloseAndFlush();
    return 2;
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

try
{
    var collector = new WindowsMonitoringCollector();
    var sender = new StateTransitionSender(
        pipeName: $"WorkPulse.Agent.{Process.GetCurrentProcess().SessionId}",
        log: msg => Log.Information("[service-pipe] {Message}", msg));

    Log.Information("WorkPulse Agent: memulai loop state-transition ke Service.");

    var observationTask = ObservationLoopAsync(collector, sender, cts.Token);
    await observationTask.ConfigureAwait(false);

    Log.Information("WorkPulse Agent berhenti normal.");
    return 0;
}
catch (OperationCanceledException) when (cts.IsCancellationRequested)
{
    Log.Information("WorkPulse Agent berhenti normal.");
    return 0;
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
{
    Log.Error(ex, "WorkPulse Agent gagal menjalankan loop observasi.");
    return 2;
}
finally
{
    Log.CloseAndFlush();
}

/// <summary>
/// Loop pengumpulan dan pengiriman state transition ke Service.
/// Hanya mengirim saat state berubah (debounce 2 detik untuk window foreground).
/// Tidak ada polling per detik.
/// </summary>
async Task ObservationLoopAsync(
    WindowsMonitoringCollector collector,
    StateTransitionSender sender,
    CancellationToken cancellationToken)
{
    Log.Information("ObservationLoop: mencoba koneksi ke Service pipe.");
    await sender.ConnectAsync(cancellationToken).ConfigureAwait(false);
    Log.Information("ObservationLoop: terhubung ke Service pipe, memulai loop state-transition.");

    ComputerState? lastReportedState = null;
    string lastReportedApp = "";
    string lastReportedTitle = "";
    DateTimeOffset? lastWindowChangeTime = null;
    string? lastForegroundApp = null;
    string? lastForegroundTitle = null;

    // Heartbeat counter untuk deteksi jeda pencatatan
    int iterationCount = 0;
    DateTimeOffset lastHeartBeatTime = DateTimeOffset.UtcNow;

    while (!cancellationToken.IsCancellationRequested)
    {
        try
        {
            // Debug/Info heartbeat setiap ~1 menit (60 iterasi dengan delay 1 detik)
            if (++iterationCount % 60 == 0)
            {
                var timeSinceLastReport = DateTimeOffset.UtcNow - lastHeartBeatTime;
                Log.Information("ObservationLoop: heartbeat OK, time_since_last_report={TimeSinceLastReport}", timeSinceLastReport);
                lastHeartBeatTime = DateTimeOffset.UtcNow;
            }

            var obs = await collector.CaptureAsync(cancellationToken).ConfigureAwait(false);
            var currentState = ResolveState(obs);
            var now = obs.Timestamp;

            string? reportApp = null;
            string? reportTitle = null;
            ComputerState? reportState = null;

            // Deteksi tidak aktivitas lama (warning)
            if (obs.IdleFor > TimeSpan.FromMinutes(10))
            {
                Log.Warning("ObservationLoop: tidak ada aktivitas selama {IdleFor} (app={App}), timestamp={Ts:O}",
                    obs.IdleFor, obs.App, now);
            }

            if (currentState == ComputerState.ActiveApp)
            {
                var app = obs.App ?? "";
                var title = obs.WindowTitle ?? "";

                // Abaikan lock screen apps - tidak laporkan sebagai ActiveApp
                // Lock screen berarti layar terkunci, biarkan Service yang mengatur state LOCKED
                if (LockScreenDetector.IsLockScreenApp(app))
                {
                    // Reset tracking, tapi jangan kirim ActiveApp untuk lock screen
                    lastForegroundApp = null;
                    lastForegroundTitle = null;
                    lastWindowChangeTime = null;
                }
                else if (app != lastForegroundApp || title != lastForegroundTitle)
                {
                    lastForegroundApp = app;
                    lastForegroundTitle = title;
                    lastWindowChangeTime = now;

                    if (lastWindowChangeTime.HasValue &&
                        (now - lastWindowChangeTime.Value).TotalSeconds >= 2.0)
                    {
                        reportApp = lastForegroundApp;
                        reportTitle = lastForegroundTitle;
                        reportState = ComputerState.ActiveApp;
                    }
                }
            }
            else
            {
                reportApp = obs.App ?? "SYSTEM";
                reportTitle = obs.WindowTitle ?? "";
                reportState = currentState;
                lastForegroundApp = null;
                lastForegroundTitle = null;
                lastWindowChangeTime = null;
            }

            if (reportState.HasValue &&
                (reportState.Value != lastReportedState ||
                 reportApp != lastReportedApp ||
                 reportTitle != lastReportedTitle))
            {
                var transitionEvent = new StateTransitionEvent
                {
                    Timestamp = now,
                    State = reportState.Value,
                    App = reportApp ?? "",
                    Title = reportTitle ?? ""
                };

                try
                {
                    await sender.SendStateTransitionAsync(transitionEvent, cancellationToken).ConfigureAwait(false);

                    lastReportedState = reportState.Value;
                    lastReportedApp = reportApp ?? "";
                    lastReportedTitle = reportTitle ?? "";

                    Log.Information(
                        "State transition dikirim: {State} app={App} title={Title} pada {Ts:O}",
                        reportState.Value, reportApp, reportTitle, now);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log.Error(ex, "Gagal mengirim state transition ke Service: {Error}", ex.Message);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Log.Information("ObservationLoop: pembatalan diminta, keluar.");
            break;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or IOException
                                    or UnauthorizedAccessException)
        {
            Log.Error(ex, "ObservationLoop: gagal mengumpulkan/mengirim state transition.");
        }

        if (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
        }
    }
}

ComputerState ResolveState(AgentObservation obs)
{
    if (!string.IsNullOrWhiteSpace(obs.MeetingSource))
        return ComputerState.ActiveApp;

    var idleThreshold = TimeSpan.FromMinutes(3);
    if (obs.IdleFor >= idleThreshold)
        return ComputerState.DesktopIdle;

    return ComputerState.ActiveApp;
}