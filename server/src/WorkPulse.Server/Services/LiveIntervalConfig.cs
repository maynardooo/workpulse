namespace WorkPulse.Server.Services;

/// <summary>
/// Interval live-state: server yang menentukan, client mengikuti.
/// Default global 2000 ms + override per client bila ada. Nilai bertahan
/// di tabel live_config (SQLite di /data) sehingga selamat dari restart
/// container — JANGAN simpan di memori saja.
/// </summary>
public static class LiveIntervalConfig
{
    public const int DefaultMs = 2000;
    public const int MinMs = 500;
    public const int MaxMs = 60000;

    /// <summary>Kunci baris default global di tabel live_config.</summary>
    public const string GlobalKey = "*";

    public static bool IsValid(int ms) => ms is >= MinMs and <= MaxMs;

    /// <summary>Interval efektif: override client &gt; default global &gt; 2000 ms.</summary>
    public static int Resolve(int? clientMs, int? globalMs) => clientMs ?? globalMs ?? DefaultMs;
}
