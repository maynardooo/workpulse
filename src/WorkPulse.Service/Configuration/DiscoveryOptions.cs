using System.ComponentModel.DataAnnotations;
using WorkPulse.Service.Uploader;

namespace WorkPulse.Service.Configuration;

/// <summary>
/// Konfigurasi discovery LAN WorkPulse (v2): client mengumumkan dirinya
/// lewat UDP broadcast supaya server menemukannya tanpa pendaftaran dulu.
/// </summary>
public sealed class DiscoveryOptions
{
    public const string SectionName = "Discovery";

    /// <summary>
    /// Discovery aktif atau tidak. Default true — fitur ini yang diminta:
    /// client mengumumkan dirinya di LAN supaya server langsung melihatnya.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Port UDP untuk pengumuman broadcast dan untuk listener di server.
    /// Default 5198 (di sebelah port HTTP server 5199).
    /// </summary>
    [Range(1, 65535)]
    public int Port { get; set; } = 5198;

    /// <summary>
    /// Jeda antar pengumuman (detik). Default 60.
    /// </summary>
    [Range(10, 3600)]
    public int IntervalSeconds { get; set; } = 60;

    /// <summary>
    /// Path berkas identitas client (GUID stabil). Kosong = default
    /// C:\ProgramData\WorkPulse\client.json.
    /// </summary>
    public string IdentityFile { get; set; } = string.Empty;

    /// <summary>Path identitas efektif (config atau default).</summary>
    public string ResolveIdentityFile() => string.IsNullOrWhiteSpace(IdentityFile)
        ? ClientIdentityStore.DefaultIdentityFile
        : IdentityFile;
}
