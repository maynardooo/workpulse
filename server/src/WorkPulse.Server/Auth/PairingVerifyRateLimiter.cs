using System.Collections.Concurrent;

namespace WorkPulse.Server.Auth;

/// <summary>
/// Rate limit percobaan kode pairing yang salah, per IP (M-1).
/// POST /pairing/verify sebelumnya hanya dibatasi 3 percobaan
/// per sesi per nama PC — tanpa batas per IP, penyerang di LAN bisa menebak
/// kode lewat sesi yang diterbitkan ulang admin, 3 kali per sesi, tanpa henti.
///
/// Aturan — sengaja MENYALIN pembatas login (WP-AUTH-004, AdminAuthService),
/// bukan berbagi penyimpanannya: kegagalan login dan kegagalan pairing adalah
/// dua hal berbeda; kunci login tidak boleh memblokir enrollment PC, begitu
/// pula sebaliknya. Bila suatu hari keduanya perlu disatukan, ekstrak
/// pelacak ini ke kelas bersama — sampai saat itu, duplikasi kecil ini
/// disengaja agar perubahan di satu jalur tidak menyentuh jalur lain.
/// - 5 kode salah per IP per 15 menit, lalu kunci sementara (429).
/// - Hanya KodeSalah yang dihitung: itulah satu-satunya hasil yang berarti
///   menebak kode. TidakDitemukan (tidak ada sesi) dan Kadaluwarsa tidak
///   bisa menebak apa pun — menghitungnya akan mengunci IP yang sah hanya
///   karena sesi kedaluwarsa atau nama salah ketik.
/// - Verify berhasil menghapus semua kegagalan IP itu (seperti login).
/// - In-memory, satu instance (sama seperti pembatas login; restart server
///   menghapus hitungan — batasan yang sama, WP-AUTH-004).
/// - Respons terkunci: 429 JSON {error, code WP-AUTH-009} + header Retry-After
///   (kode yang sama dengan middleware rate limit ingest/live).
/// </summary>
public sealed class PairingVerifyRateLimiter
{
    public const int MaxFailures = 5;
    public static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(15);

    private readonly ConcurrentDictionary<string, List<DateTimeOffset>> _failures = new(StringComparer.Ordinal);

    /// <summary>Apakah IP ini terkunci (sudah 5 kode salah dalam 15 menit terakhir)?</summary>
    public bool IsLocked(string ip)
    {
        PruneFailures(ip);
        return _failures.TryGetValue(ip, out var list) && list.Count >= MaxFailures;
    }

    /// <summary>Sisa detik sampai kunci terbuka (untuk header Retry-After).</summary>
    public int LockedRetryAfterSeconds(string ip)
    {
        if (!_failures.TryGetValue(ip, out var list) || list.Count == 0)
        {
            return (int)FailureWindow.TotalSeconds;
        }

        var oldest = list.Min();
        var remaining = oldest.Add(FailureWindow) - DateTimeOffset.UtcNow;
        return Math.Max(1, (int)Math.Ceiling(remaining.TotalSeconds));
    }

    /// <summary>Catat satu kode salah dari IP ini.</summary>
    public void RecordFailure(string ip)
    {
        PruneFailures(ip);
        _failures.AddOrUpdate(ip,
            _ => new List<DateTimeOffset> { DateTimeOffset.UtcNow },
            (_, list) => { lock (list) { list.Add(DateTimeOffset.UtcNow); } return list; });
    }

    /// <summary>Hapus semua kegagalan IP ini (dipanggil saat verify berhasil).</summary>
    public void ResetFailures(string ip) => _failures.TryRemove(ip, out _);

    private void PruneFailures(string ip)
    {
        if (!_failures.TryGetValue(ip, out var list))
        {
            return;
        }

        var cutoff = DateTimeOffset.UtcNow - FailureWindow;
        lock (list)
        {
            list.RemoveAll(t => t < cutoff);
        }
    }
}
