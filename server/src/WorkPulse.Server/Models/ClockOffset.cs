namespace WorkPulse.Server.Models;

/// <summary>
/// Selisih jam satu client terhadap jam server (UTC), dilaporkan client
/// lewat POST /live (field clock_* opsional) dan disimpan di SQLite
/// (tabel client_clock_offsets) supaya tetap tampil setelah restart.
/// Definisi offset: jam client UTC − jam server UTC, dalam detik
/// (positif = jam client lebih maju). Kontrak field dengan frontend:
/// clock_offset_seconds, clock_last_client_time, clock_server_time,
/// clock_threshold_seconds, clock_exceeds_threshold, clock_sync_status.
/// </summary>
public sealed record ClockOffset
{
    public required string ClientId { get; init; }
    public required double OffsetSeconds { get; init; }
    public required DateTimeOffset ClientTime { get; init; }
    public required DateTimeOffset ServerTime { get; init; }
    public required int ThresholdSeconds { get; init; }
    public required bool ExceedsThreshold { get; init; }
    public required string SyncStatus { get; init; }
    public required DateTimeOffset UpdatedAt { get; init; }
}

/// <summary>
/// Ambang selisih jam (detik) + kunci pengaturannya. Satu sumber kebenaran
/// untuk LiveEndpoints (GetConfig), TimeEndpoints (POST /admin/clock-threshold)
/// dan validasi field clock_* di TryParseLivePayload.
/// </summary>
public static class ClockThreshold
{
    /// <summary>Kunci di tabel productivity_settings.</summary>
    public const string SettingKey = "clock.threshold_seconds";

    /// <summary>Ambang default bila belum pernah diatur admin (60 detik).</summary>
    public const int DefaultSeconds = 60;

    public const int MinSeconds = 1;
    public const int MaxSeconds = 3600;

    /// <summary>Offset maksimum yang diterima: ±24 jam (86400 detik).</summary>
    public const double MaxOffsetSeconds = 86400;

    public static bool IsValid(int seconds) => seconds is >= MinSeconds and <= MaxSeconds;

    /// <summary>Nilai tersimpan (string) → detik; default bila absen/tidak valid.</summary>
    public static int ParseOrDefault(string? raw) =>
        int.TryParse(raw, out var value) && IsValid(value) ? value : DefaultSeconds;
}
