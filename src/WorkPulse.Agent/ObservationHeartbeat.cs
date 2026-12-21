using System;
using Serilog;
using WorkPulse.Core.Collection;

namespace WorkPulse.Agent;

/// <summary>
/// Mengatur pencatatan heartbeat berkala pada loop observasi agen.
/// Memanggil <see cref="ILogger"/> setiap 60 iterasi (default).
/// Kegagalan pencatatan heartbeat dicatat sebagai Error agar tidak hilang dari log.
/// </summary>
public sealed class ObservationHeartbeat : IDisposable
{
    private const int HeartbeatIntervalIterations = 60;

    private readonly ILogger _logger;
    private readonly IClock _clock;
    private int _iterationCount;
    private DateTimeOffset _lastHeartBeatTime;

    public ObservationHeartbeat(ILogger logger, IClock? clock = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _clock = clock ?? new SystemClock();
        _lastHeartBeatTime = _clock.Now;
    }

    public void Tick()
    {
        if (++_iterationCount % HeartbeatIntervalIterations != 0)
            return;

        try
        {
            var now = _clock.Now;
            var timeSinceLastReport = now - _lastHeartBeatTime;
            _logger.Information("ObservationLoop: heartbeat OK, time_since_last_report={TimeSinceLastReport}", timeSinceLastReport);
            _lastHeartBeatTime = now;
        }
        catch (Exception ex)
        {
            // Kegagalan pencatatan heartbeat harus dicatat sebagai Error, tidak diabaikan.
            _logger.Error(ex, "ObservationLoop: gagal mencatat heartbeat.");
        }
    }

    public void Dispose()
    {
        // Tidak ada sumber daya terkelola untuk dibuang saat ini.
    }
}