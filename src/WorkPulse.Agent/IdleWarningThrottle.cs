namespace WorkPulse.Agent;

/// <summary>
/// Throttle warning idle berulang (WP-AGENT-012).
///
/// Tanpa throttle, <c>IdleFor &gt; 10 menit</c> menulis satu Warning
/// tiap iterasi loop (~1 detik) — 39.408 baris dalam sehari (27 Des
/// 2026). Pola mengikuti <c>LiveStateReporter</c> sisi Service
/// (<c>SendFailureLogEvery = 30</c>): warning pertama, lalu tiap ke-30.
/// Pada interval loop ~1 detik, itu berarti satu warning tiap ~30 detik
/// selama idle berkelanjutan — cukup untuk mendeteksi kondisi, tanpa
/// membanjiri log.
/// </summary>
public sealed class IdleWarningThrottle
{
    /// <summary>Log warning idle pertama, lalu tiap kemunculan ke-N ini.</summary>
    public const int LogEvery = 30;

    private int _count;

    /// <summary>
    /// Catat satu kemunculan kondisi idle; kembalikan true bila warning
    /// boleh ditulis (kemunculan pertama atau kelipatan ke-30).
    /// </summary>
    public bool ShouldLog()
    {
        _count++;
        return _count == 1 || _count % LogEvery == 0;
    }

    /// <summary>Jumlah kemunculan kondisi idle yang sudah dicatat.</summary>
    public int Count => _count;
}
