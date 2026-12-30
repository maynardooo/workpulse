using System;
using System.Threading;
using System.Threading.Tasks;
using Serilog;
using WorkPulse.Agent.Ipc;
using WorkPulse.Core.Collection;

namespace WorkPulse.Agent;

/// <summary>
/// Mengatur pencatatan heartbeat berkala pada loop observasi agen.
/// - Menulis log lokal setiap 60 iterasi (default).
/// - Mengirim pesan heartbeat ke Service lewat pipe setiap
///   <see cref="DefaultSendInterval"/> (15 detik) bila ada
///   <see cref="IHeartbeatSender"/> — interval ini harus di bawah timeout
///   watchdog Service (45 detik, HeartbeatOptions.TimeoutSeconds) agar
///   Agent yang hang terdeteksi dan di-restart.
/// Kegagalan pengiriman heartbeat dicatat, tidak melempar: Agent tidak boleh
/// crash hanya karena Service sedang tidak terjangkau.
/// </summary>
public sealed class ObservationHeartbeat : IDisposable
{
    private const int HeartbeatIntervalIterations = 60;

    /// <summary>
    /// Jeda antar pengiriman heartbeat. 15 detik = HeartbeatOptions.IntervalSeconds
    /// di Service; memberi margin 3x terhadap timeout 45 detik.
    /// </summary>
    public static readonly TimeSpan DefaultSendInterval = TimeSpan.FromSeconds(15);

    private readonly ILogger _logger;
    private readonly IClock _clock;
    private readonly IHeartbeatSender? _sender;
    private readonly TimeSpan _sendInterval;
    private int _iterationCount;
    private DateTimeOffset _lastHeartBeatTime;
    private DateTimeOffset _lastSentHeartbeatTime;

    public ObservationHeartbeat(
        ILogger logger,
        IClock? clock = null,
        IHeartbeatSender? sender = null,
        TimeSpan? sendInterval = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _clock = clock ?? new SystemClock();
        _sender = sender;
        _sendInterval = sendInterval ?? DefaultSendInterval;
        if (_sendInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(sendInterval), "Interval pengiriman heartbeat harus positif.");
        _lastHeartBeatTime = _clock.Now;
        _lastSentHeartbeatTime = _clock.Now;
    }

    /// <summary>
    /// Satu iterasi loop observasi: tulis log tiap 60 iterasi dan kirim
    /// heartbeat ke Service bila sudah waktunya. Tidak pernah melempar.
    /// </summary>
    public async Task TickAsync(CancellationToken cancellationToken = default)
    {
        if (++_iterationCount % HeartbeatIntervalIterations == 0)
        {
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

        if (_sender is null)
            return;

        var sendNow = _clock.Now;
        if (sendNow - _lastSentHeartbeatTime < _sendInterval)
            return;

        try
        {
            var sent = await _sender.SendHeartbeatAsync(cancellationToken).ConfigureAwait(false);
            // Geser penanda kirim apa pun hasilnya: percobaan berikutnya
            // tetap satu interval lagi, supaya kegagalan berulang tidak
            // membanjiri log (satu percobaan per interval sudah cukup —
            // bila pipe mati lebih dari 45 detik, watchdog Service yang
            // me-restart Agent).
            _lastSentHeartbeatTime = sendNow;
            if (!sent)
            {
                _logger.Warning("ObservationLoop: heartbeat ke Service gagal terkirim; coba lagi pada interval berikutnya.");
            }
        }
        catch (Exception ex)
        {
            // Pengiriman heartbeat tidak boleh membunuh loop observasi.
            _logger.Error(ex, "ObservationLoop: gagal mengirim heartbeat ke Service.");
        }
    }

    public void Dispose()
    {
        // Tidak ada sumber daya terkelola untuk dibuang saat ini.
    }
}
