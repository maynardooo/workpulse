using System.ComponentModel.DataAnnotations;

namespace WorkPulse.Service.Configuration;

/// <summary>
/// Konfigurasi reporter live-state (v2): pengirim status saat ini ke server
/// tiap interval yang ditentukan server (default 2000 ms, seperti btop).
/// </summary>
public sealed class LiveStateOptions
{
    public const string SectionName = "LiveState";

    /// <summary>Reporter live-state aktif atau tidak. Default true.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Jeda kirim awal (ms) sebelum interval dari server berhasil diambil.
    /// Juga dipakai sebagai fallback bila server tidak terjangkau.
    /// Server boleh mengubahnya lewat GET /clients/{id}/config; nilai di luar
    /// 500–60000 ms diabaikan reporter. Default 2000.
    /// </summary>
    [Range(500, 60000)]
    public int DefaultIntervalMs { get; set; } = 2000;

    /// <summary>
    /// Seberapa sering reporter mengambil ulang interval dari server (detik).
    /// Default 30.
    /// </summary>
    [Range(10, 300)]
    public int ConfigRefreshSeconds { get; set; } = 30;
}
