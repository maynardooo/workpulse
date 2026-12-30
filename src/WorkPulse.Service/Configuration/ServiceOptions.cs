using System.ComponentModel.DataAnnotations;

namespace WorkPulse.Service.Configuration;

/// <summary>
/// Konfigurasi utama Windows Service WorkPulse (v2).
/// </summary>
public sealed class ServiceOptions
{
    public const string SectionName = "Service";

    /// <summary>
    /// Path lengkap ke executable WorkPulseAgent.exe.
    /// </summary>
    [Required]
    public string AgentExePath { get; set; } = string.Empty;

    /// <summary>
    /// Working directory untuk proses Agent (biasanya folder instalasi Agent).
    /// </summary>
    [Required]
    public string AgentWorkingDir { get; set; } = string.Empty;

    /// <summary>
    /// Interval polling enumerasi sesi aktif (detik). Default 30.
    /// </summary>
    [Range(5, 300)]
    public int SessionPollIntervalSeconds { get; set; } = 30;

    /// <summary>
    /// Interval terbuka yang sudah berjalan selama ini (menit) dipecah menjadi baris
    /// JSONL lalu dibuka lagi dengan state yang sama. Mencegah sesi panjang tanpa
    /// pergantian state (mis. nonton pasif) tidak tercatat sama sekali. Default 15.
    /// </summary>
    [Range(1, 1440)]
    public int IntervalSplitMinutes { get; set; } = 15;

    /// <summary>
    /// Opsi peluncuran Agent.
    /// </summary>
    public AgentLaunchOptions AgentLaunch { get; set; } = new();

    /// <summary>
    /// Opsi kebijakan restart Agent.
    /// </summary>
    public RestartPolicyOptions RestartPolicy { get; set; } = new();

    /// <summary>
    /// Opsi watchdog Agent.
    /// </summary>
    public WatchdogOptions Watchdog { get; set; } = new();

    /// <summary>
    /// Folder data produksi untuk JSONL state transition (v2).
    /// </summary>
    public string DataDirectory { get; set; } = @"C:\ProgramData\WorkPulse\Data\";

    /// <summary>
    /// Seam tes (internal, tidak bisa diisi dari konfigurasi): bila true,
    /// worker tidak berlangganan SystemEvents (power/session ending) dan
    /// tidak menjalankan fallback Event Log saat start. Default false —
    /// perilaku produksi tidak berubah. Dipakai tes yang harus deterministik
    /// terhadap event OS (StopAsync_ClosesOpenInterval): di runner Windows,
    /// event power atau entri shutdown di Event Log image bisa mengubah
    /// state machine / menulis marker selama jendela tes.
    /// </summary>
    internal bool DisableOsEventSourcesForTests { get; set; }
}