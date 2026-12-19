using System.ComponentModel.DataAnnotations;

namespace MonitoringKantor.Service.Configuration;

/// <summary>
/// Konfigurasi utama Windows Service.
/// </summary>
public sealed class ServiceOptions
{
    public const string SectionName = "Service";

    /// <summary>
    /// Path lengkap ke executable MonitorAgent.exe.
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
    /// Folder data produksi untuk laporan harian.
    /// </summary>
    public string DataDirectory { get; set; } = @"C:\ProgramData\MonitoringKantor\Data\";
}