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

    var queue = new TransitionQueue();
    var observationTask = ObservationLoopAsync(collector, sender, queue, cts.Token);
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
    TransitionQueue queue,
    CancellationToken cancellationToken)
{
    Log.Information("ObservationLoop: mencoba koneksi ke Service pipe.");
    await sender.ConnectAsync(cancellationToken).ConfigureAwait(false);
    Log.Information("ObservationLoop: terhubung ke Service pipe, memulai loop state-transition.");

    // Replay antrean offline setelah koneksi terhubung
    if (queue.HasItems())
    {
        var queued = queue.DequeueAll();
        Log.Information("ObservationLoop: replay {Count} transisi dari antrean offline.", queued.Count);
        foreach (var t in queued)
        {
            var transitionEvent = new StateTransitionEvent
            {
                Timestamp = t.End,
                State = t.State,
                App = t.App,
                Title = t.Title
            };
            var replayResult = await sender.SendStateTransitionAsync(transitionEvent, cancellationToken).ConfigureAwait(false);
            if (!replayResult.Success && !replayResult.IsExplicitlyRejected)
            {
                // Jika replay juga gagal (bukan penolakan eksplisit), masukkan kembali ke antrean
                queue.Enqueue(t);
                break;
            }
        }
    }

    ComputerState? lastReportedState = null;
    string lastReportedApp = "";
    string lastReportedTitle = "";

    var heartbeat = new ObservationHeartbeat(Log.Logger);
    var debouncer = new ForegroundDebouncer();

    // Watchdog independen: mencatat timestamp iterasi loop terakhir selesai.
    // Jika selisih melebihi ~3x interval normal, log CRITICAL dan self-restart.
    var lastIterationCompletedUtc = DateTimeOffset.UtcNow;
    const int WatchdogStallThresholdSeconds = 9; // 3 x interval 3 detik (capture timeout)
    using var watchdogCts = new CancellationTokenSource();
    var watchdogTask = WatchdogLoopAsync(
        Log.Logger,
        () => lastIterationCompletedUtc,
        WatchdogStallThresholdSeconds,
        watchdogCts.Token);

    while (!cancellationToken.IsCancellationRequested)
    {
        try
        {
            heartbeat.Tick();

            Log.Information("ObservationLoop: mulai capture foreground window.");
            var captureStartUtc = DateTimeOffset.UtcNow;
            var obs = await collector.CaptureAsync(cancellationToken).ConfigureAwait(false);
            Log.Information(
                "ObservationLoop: capture selesai dalam {CaptureMs} ms, app={App}, title={Title}.",
                (DateTimeOffset.UtcNow - captureStartUtc).TotalMilliseconds,
                obs.App,
                obs.WindowTitle ?? string.Empty);
            ComputerState currentState = ResolveState(obs);
            var now = obs.Timestamp;

            string? reportApp = null;
            string? reportTitle = null;
            ComputerState? reportState = null;
            DateTimeOffset eventTimestamp = now; // Default timestamp for the transition event

            // Temuan 7: When transitioning to DesktopIdle, use last input time as the transition point
            // This ensures ActiveApp interval closes at actual input stop, not idle detection time.
            // The Service will handle the case where timestamp would be earlier than state start.
            if (currentState == ComputerState.DesktopIdle && obs.IdleFor > TimeSpan.Zero)
            {
                // Calculate when the user actually stopped interacting
                var lastInputTime = now - obs.IdleFor;
                // Use lastInputTime as the event timestamp - Service will validate it
                eventTimestamp = lastInputTime;
            }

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

                var result = debouncer.Process(ComputerState.ActiveApp, app, title, now);
                if (result.HasValue)
                {
                    reportApp = result.Value.App;
                    reportTitle = result.Value.Title;
                    reportState = result.Value.State;
                }
            }
            else
            {
                // For non-ActiveApp states (DesktopIdle, Locked, Sleep, Shutdown),
                // reset the debouncer to clear "already reported" status
                // This fixes Temuan 4: after lock/unlock, first ActiveApp should be sent
                debouncer.ResetOnStateChange();
                var result = debouncer.Process(currentState, obs.App ?? "SYSTEM", obs.WindowTitle ?? "", now);
                if (result.HasValue)
                {
                    reportApp = result.Value.App;
                    reportTitle = result.Value.Title;
                    reportState = result.Value.State;
                }
            }

            if (reportState.HasValue &&
                (reportState.Value != lastReportedState ||
                 reportApp != lastReportedApp ||
                 reportTitle != lastReportedTitle))
            {
                var transitionEvent = new StateTransitionEvent
                {
                    Timestamp = eventTimestamp, // Use calculated timestamp for idle transitions
                    State = reportState.Value,
                    App = reportApp ?? "",
                    Title = reportTitle ?? ""
                };

                // Temuan 6: Only update lastReported* after successful ack
                // SendStateTransitionAsync now returns a SendResult
                Log.Information("ObservationLoop: mengirim transisi ke pipe, app={App} title={Title}.",
                    reportApp, reportTitle);
                var sendStartUtc = DateTimeOffset.UtcNow;
                var sendResult = await sender.SendStateTransitionAsync(transitionEvent, cancellationToken).ConfigureAwait(false);
                
                if (sendResult.Success)
                {
                    Log.Information(
                        "ObservationLoop: transisi terkirim dalam {SendMs} ms, state={State} app={App} title={Title} pada {Ts:O}",
                        (DateTimeOffset.UtcNow - sendStartUtc).TotalMilliseconds,
                        reportState.Value, reportApp, reportTitle, now);

                    // Only update lastReported* on successful send
                    lastReportedState = reportState.Value;
                    lastReportedApp = reportApp ?? "";
                    lastReportedTitle = reportTitle ?? "";
                }
                else
                {
                    if (sendResult.IsExplicitlyRejected)
                    {
                        Log.Warning(
                            "ObservationLoop: transisi ditolak Service (alasan={Error}), tidak masuk antrean.",
                            sendResult.ErrorMessage);
                        // Update lastReported* agar tidak mencoba ulang event yang sama
                        lastReportedState = reportState.Value;
                        lastReportedApp = reportApp ?? "";
                        lastReportedTitle = reportTitle ?? "";
                    }
                    else
                    {
                        Log.Warning(
                            "ObservationLoop: gagal kirim transisi (masuk antrean offline): {Error}",
                            sendResult.ErrorMessage);
                        // Enqueue untuk dikirim ulang saat pipe tersambung
                        var enqueueTransition = StateTransition.Create(
                            eventTimestamp, now,
                            reportState.Value, reportApp ?? "", reportTitle ?? "");
                        queue.Enqueue(enqueueTransition);
                    }
                    // Don't update lastReported* for transport failures - will retry on next iteration
                }
            }
            lastIterationCompletedUtc = DateTimeOffset.UtcNow;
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
            // Jangan perbarui lastForegroundApp / lastForegroundTitle saat capture gagal,
            // supaya capture berikutnya yang berhasil tetap mendeteksi perubahan dan
            // mengirim transisinya (observasi yang gagal tidak menghilangkan deteksi
            // pergantian aplikasi).
        }

        if (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
        }
    }

    watchdogCts.Cancel();
    try { await watchdogTask.ConfigureAwait(false); } catch { }
}

/// <summary>
/// Watchdog independen yang berjalan seiring loop observasi. Jika selisih waktu
/// antara sekarang dan iterasi loop terakhir selesai melebihi ambang batas,
/// log CRITICAL dan mematikan proses Agent dengan kode keluar khusus agar
/// wrapper/installer dapat memulai ulang secara otomatis (self-restart).
/// </summary>
static async Task WatchdogLoopAsync(
    Serilog.ILogger logger,
    Func<DateTimeOffset> getLastIterationCompletedUtc,
    int stallThresholdSeconds,
    CancellationToken cancellationToken)
{
    try
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);

            var lastCompleted = getLastIterationCompletedUtc();
            var stallSeconds = (DateTimeOffset.UtcNow - lastCompleted).TotalSeconds;
            if (stallSeconds > stallThresholdSeconds)
            {
                logger.ForContext<Program>().Error(
                    "ObservationLoop stall terdeteksi: iterasi terakhir selesai {StallSeconds:F1} detik yang lalu (ambang {Threshold} detik). Mematikan proses Agent untuk self-restart.",
                    stallSeconds, stallThresholdSeconds);
                Environment.Exit(3); // Kode keluar khusus: observation loop stall
            }
        }
    }
    catch (OperationCanceledException) { }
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