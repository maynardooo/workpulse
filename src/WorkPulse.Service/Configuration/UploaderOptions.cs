using System.ComponentModel.DataAnnotations;

namespace WorkPulse.Service.Configuration;

/// <summary>
/// Konfigurasi uploader WorkPulse (v2): pendorong baris JSONL ke server.
/// </summary>
public sealed class UploaderOptions
{
    public const string SectionName = "Uploader";

    /// <summary>
    /// Uploader aktif atau tidak. Default false — Service tetap merekam
    /// lokal tanpa server sampai admin mendaftarkan client ini.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Base URL server, mis. http://<IP-server>:5199 (LAN kantor) atau
    /// http://127.0.0.1:5199 (testing lokal). Tanpa trailing slash.
    /// Kosong = belum dikonfigurasi, uploader tidak jalan.
    /// </summary>
    public string ServerBaseUrl { get; set; } = string.Empty;

    /// <summary>
    /// Identitas client ini (GUID, dibuat admin saat pendaftaran).
    /// Kosong = belum dikonfigurasi, uploader tidak jalan.
    /// </summary>
    public string ClientId { get; set; } = string.Empty;

    /// <summary>
    /// Path berkas token terproteksi DPAPI. Kosong = default
    /// C:\ProgramData\WorkPulse\Auth\token.dat.
    /// </summary>
    public string TokenFile { get; set; } = string.Empty;

    /// <summary>
    /// Path berkas checkpoint upload (cursor). Kosong = default
    /// C:\ProgramData\WorkPulse\Upload\upload-cursor.json.
    /// </summary>
    public string CursorFile { get; set; } = string.Empty;

    /// <summary>
    /// Jeda antar siklus upload saat tidak ada backoff (detik). Default 90.
    /// </summary>
    [Range(10, 3600)]
    public int CadenceSeconds { get; set; } = 90;

    /// <summary>
    /// Baris maksimum per batch HTTP (server menolak &gt; 500). Default 500.
    /// </summary>
    [Range(1, 500)]
    public int MaxBatchSize { get; set; } = 500;

    /// <summary>
    /// Plafon backoff saat server tidak terjangkau (detik). Default 600.
    /// </summary>
    [Range(10, 3600)]
    public int MaxBackoffSeconds { get; set; } = 600;

    /// <summary>Path token efektif (config atau default di Auth\).</summary>
    public string ResolveTokenFile() => string.IsNullOrWhiteSpace(TokenFile)
        ? @"C:\ProgramData\WorkPulse\Auth\token.dat"
        : TokenFile;

    /// <summary>Path cursor efektif (config atau default di Upload\).</summary>
    public string ResolveCursorFile() => string.IsNullOrWhiteSpace(CursorFile)
        ? @"C:\ProgramData\WorkPulse\Upload\upload-cursor.json"
        : CursorFile;
}
