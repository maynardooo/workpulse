using System.Runtime.InteropServices;

namespace WorkPulse.Service.LiveState;

/// <summary>
/// Satu pengukuran selisih jam client vs server (UTC). Offset positif =
/// jam client lebih maju dari jam server. Status: "synced" (|offset| ≤
/// ambang), "ahead" (offset > ambang), "behind" (offset < −ambang).
/// "unknown" dipakai server bila belum ada pengukuran — client tidak
/// pernah membuat status itu sendiri (tanpa pengukuran, tidak ada
/// ClockMeasurement sama sekali).
/// </summary>
public sealed record ClockMeasurement(
    double OffsetSeconds,
    DateTimeOffset ClientTime,
    DateTimeOffset ServerTime,
    int ThresholdSeconds,
    bool ExceedsThreshold,
    string SyncStatus);

/// <summary>
/// Logika murni TimeSync (tanpa I/O): hitung offset + status dari dua
/// jam UTC dan ambang. Dipisah supaya bisa dites tanpa HTTP/jam sistem.
/// Semua waktu dinormalisasi ke UTC — zona waktu lokal tidak berpengaruh.
/// </summary>
public static class ClockSync
{
    public const int DefaultThresholdSeconds = 60;
    public const int MinThresholdSeconds = 1;
    public const int MaxThresholdSeconds = 3600;

    public const string StatusSynced = "synced";
    public const string StatusAhead = "ahead";
    public const string StatusBehind = "behind";
    public const string StatusUnknown = "unknown";

    public static bool IsValidThreshold(int seconds) => seconds is >= MinThresholdSeconds and <= MaxThresholdSeconds;

    /// <summary>Hitung offset (client UTC − server UTC, detik) + status.</summary>
    public static ClockMeasurement Measure(DateTimeOffset clientTime, DateTimeOffset serverTime, int thresholdSeconds)
    {
        var threshold = Math.Clamp(thresholdSeconds, MinThresholdSeconds, MaxThresholdSeconds);
        var offset = (clientTime.ToUniversalTime() - serverTime.ToUniversalTime()).TotalSeconds;
        var exceeds = Math.Abs(offset) > threshold;
        var status = offset > threshold
            ? StatusAhead
            : offset < -threshold
                ? StatusBehind
                : StatusSynced;
        return new ClockMeasurement(offset, clientTime, serverTime, threshold, exceeds, status);
    }
}

/// <summary>
/// Penyetel jam sistem (UTC). Dipisah sebagai interface supaya tes bisa
/// memakai fake — penyetelan jam nyata butuh hak admin dan hanya ada di
/// Windows (kernel32 SetSystemTime).
/// </summary>
public interface ISystemTimeSetter
{
    /// <summary>Set jam sistem ke <paramref name="utc"/> (UTC). False bila
    /// platform tidak mendukung / panggilan gagal — tidak pernah throw.</summary>
    bool TrySetUtc(DateTimeOffset utc);
}

/// <summary>
/// Implementasi Windows: P/Invoke kernel32 SetSystemTime (SYSTEMTIME
/// dalam UTC). Di luar Windows mengembalikan false (tanpa throw) — pemanggil
/// juga menjaga dengan OperatingSystem.IsWindows(). Butuh hak admin;
/// tanpa itu SetSystemTime mengembalikan false.
/// </summary>
public sealed class WindowsSystemTimeSetter : ISystemTimeSetter
{
    public bool TrySetUtc(DateTimeOffset utc)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            var utcTime = utc.ToUniversalTime();
            var systemTime = new SystemTime
            {
                Year = (ushort)utcTime.Year,
                Month = (ushort)utcTime.Month,
                Day = (ushort)utcTime.Day,
                DayOfWeek = (ushort)utcTime.DayOfWeek,
                Hour = (ushort)utcTime.Hour,
                Minute = (ushort)utcTime.Minute,
                Second = (ushort)utcTime.Second,
                Milliseconds = (ushort)utcTime.Millisecond,
            };
            return SetSystemTime(ref systemTime);
        }
        catch (Exception)
        {
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemTime
    {
        public ushort Year;
        public ushort Month;
        public ushort DayOfWeek;
        public ushort Day;
        public ushort Hour;
        public ushort Minute;
        public ushort Second;
        public ushort Milliseconds;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetSystemTime(ref SystemTime time);
}
