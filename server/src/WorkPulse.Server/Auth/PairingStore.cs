using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace WorkPulse.Server.Auth;

/// <summary>
/// Tempat penyimpanan sesi enrollment PC dengan kode pairing 6 digit (in-memory, aman untuk thread).
/// Kode berganti tiap 30 detik dan setiap sesi berlaku 5 menit. Server HANYA menyimpan
/// hash SHA-256 dari kode; plaintext kode hanya ada di memori untuk jendela yang sedang aktif
/// dan tidak pernah ditulis ke log atau file.
/// </summary>
public sealed class PairingStore
{
    private const int PanjangKode = 6;
    private const int DurasiJendelaDetik = 30;
    private const int MasaBerlakuMenit = 5;
    private const int MaksimumPercobaan = 3;

    private readonly TimeProvider _timeProvider;
    private readonly ILogger<PairingStore> _logger;
    private readonly object _kunci = new();
    private readonly Dictionary<string, Sesi> _sesiPerPc = new(StringComparer.Ordinal);

    public PairingStore()
        : this(TimeProvider.System, null)
    {
    }

    public PairingStore(TimeProvider timeProvider)
        : this(timeProvider, null)
    {
    }

    public PairingStore(TimeProvider timeProvider, ILogger<PairingStore>? logger)
    {
        _timeProvider = timeProvider;
        _logger = logger ?? NullLogger<PairingStore>.Instance;
    }

    /// <summary>
    /// Hasil penerbitan sesi: id klien, kode plaintext 6 digit, dan waktu kedaluwarsa.
    /// </summary>
    public sealed record HasilTerbit(Guid ClientId, string Kode, DateTimeOffset Kadaluwarsa);

    /// <summary>
    /// Hasil pemeriksaan kode sekarang untuk suatu PC (kode plaintext + sisa detik jendela).
    /// Null bila PC tidak memiliki sesi aktif.
    /// </summary>
    public sealed record KodeSaatIni(string Kode, int SisaDetikJendela, DateTimeOffset Kadaluwarsa);

    /// <summary>
    /// Hasil verifikasi kode.
    /// </summary>
    public sealed record HasilVerifikasi(StatusVerifikasi Hasil, Guid? ClientId);

    /// <summary>
    /// Hasil verifikasi.
    /// </summary>
    public enum StatusVerifikasi
    {
        Berhasil,
        KodeSalah,
        Kadaluwarsa,
        TidakDitemukan,
    }

    /// <summary>
    /// Satu sesi enrollment per nama PC.
    /// </summary>
    private sealed class Sesi
    {
        public string NamaPc { get; }
        public Guid ClientId { get; }
        public DateTimeOffset Kadaluwarsa { get; }
        public DateTimeOffset MulaiJendela { get; set; }
        public string Kode { get; set; } = string.Empty; // plaintext, hanya di memori untuk jendela aktif
        public byte[] KodeHash { get; set; } = Array.Empty<byte>();
        public int Percobaan { get; set; }
        public bool Ditutup { get; set; }

        public Sesi(string namaPc, Guid clientId, DateTimeOffset kadaluwarsa,
            DateTimeOffset mulaiJendela, string kode, byte[] kodeHash)
        {
            NamaPc = namaPc;
            ClientId = clientId;
            Kadaluwarsa = kadaluwarsa;
            MulaiJendela = mulaiJendela;
            Kode = kode;
            KodeHash = kodeHash;
        }
    }

    /// <summary>
    /// Terbitkan sesi baru untuk <paramref name="namaPc"/> yang berlaku 5 menit.
    /// Kode 6 digit acak digenerate untuk jendela 30 detik yang sedang berlaku.
    /// Issue ulang untuk PC yang sama menutup sesi lama (kode lama langsung mati).
    /// </summary>
    public HasilTerbit Terbit(string namaPc)
    {
        ValidasiNamaPc(namaPc);

        var sekarang = _timeProvider.GetUtcNow();
        var kadaluwarsa = sekarang.AddMinutes(MasaBerlakuMenit);
        var mulaiJendela = AwalJendela(sekarang);
        var kode = GenerateKode();
        var kodeHash = HashKode(kode);
        Guid clientId;

        lock (_kunci)
        {
            // Bersihkan sesi mati (ditutup/kedaluwarsa) supaya dict
            // in-memory tidak tumbuh tanpa batas.
            foreach (var nama in _sesiPerPc.Values
                .Where(s => s.Ditutup || sekarang >= s.Kadaluwarsa)
                .Select(s => s.NamaPc).ToList())
            {
                _sesiPerPc.Remove(nama);
            }

            if (_sesiPerPc.TryGetValue(namaPc, out var lama))
            {
                _sesiPerPc.Remove(namaPc);
                _logger.LogInformation(
                    "Sesi pairing lama untuk '{NamaPc}' ditutup (issue ulang)", namaPc);
            }

            var sesi = new Sesi(namaPc, clientId = Guid.NewGuid(), kadaluwarsa,
                mulaiJendela, kode, kodeHash);
            _sesiPerPc[namaPc] = sesi;
        }

        _logger.LogInformation(
            "Sesi pairing untuk '{NamaPc}' diterbitkan, berlaku hingga {Kadaluwarsa}",
            namaPc, kadaluwarsa);

        return new HasilTerbit(clientId, kode, kadaluwarsa);
    }

    /// <summary>
    /// Kode plaintext saat ini untuk <paramref name="namaPc"/> beserta sisa detik jendela.
    /// Mengembalikan null bila tidak ada sesi aktif. Jika jendela 30 detik sudah berganti,
    /// kode baru digenerate untuk jendela baru.
    /// </summary>
    public KodeSaatIni? KodeSekarang(string namaPc)
    {
        ValidasiNamaPc(namaPc);

        lock (_kunci)
        {
            if (!_sesiPerPc.TryGetValue(namaPc, out var sesi))
                return null;
            if (sesi.Ditutup)
                return null;

            var sekarang = _timeProvider.GetUtcNow();
            if (sekarang >= sesi.Kadaluwarsa)
                return null; // sesi sudah kedaluwarsa, tidak ada kode aktif

            PastikanKodeKini(sesi, sekarang);

            var akhirJendela = sesi.MulaiJendela.AddSeconds(DurasiJendelaDetik);
            var sisaDetik = (int)(akhirJendela - sekarang).TotalSeconds;
            if (sisaDetik < 0)
                sisaDetik = 0;

            return new KodeSaatIni(sesi.Kode, sisaDetik, sesi.Kadaluwarsa);
        }
    }

    /// <summary>
    /// Verifikasi <paramref name="kode"/> untuk <paramref name="namaPc"/> dengan perbandingan
    /// hash SHA-256 menggunakan <see cref="CryptographicOperations.FixedTimeEquals"/>.
    /// Kode sekali pakai: sesi langsung ditutup setelah berhasil.
    /// </summary>
    public HasilVerifikasi Verifikasi(string namaPc, string? kode)
    {
        ValidasiNamaPc(namaPc);

        lock (_kunci)
        {
            if (!_sesiPerPc.TryGetValue(namaPc, out var sesi))
            {
                _logger.LogWarning(
                    "Verifikasi pairing untuk '{NamaPc}' gagal: tidak ada sesi aktif", namaPc);
                return new HasilVerifikasi(StatusVerifikasi.TidakDitemukan, null);
            }

            if (sesi.Ditutup)
            {
                _logger.LogWarning(
                    "Verifikasi pairing untuk '{NamaPc}' gagal: tidak ada sesi aktif", namaPc);
                return new HasilVerifikasi(StatusVerifikasi.TidakDitemukan, null);
            }

            var sekarang = _timeProvider.GetUtcNow();
            if (sekarang >= sesi.Kadaluwarsa)
            {
                _logger.LogWarning(
                    "Verifikasi pairing untuk '{NamaPc}' gagal: sesi kedaluwarsa", namaPc);
                return new HasilVerifikasi(StatusVerifikasi.Kadaluwarsa, null);
            }

            PastikanKodeKini(sesi, sekarang);

            if (!KodeValid(kode))
            {
                return KodeSalah(sesi, "format kode tidak valid (harus 6 digit angka)");
            }

            var hashInput = HashKode(kode!);
            var cocok = CryptographicOperations.FixedTimeEquals(sesi.KodeHash, hashInput);
            if (cocok)
            {
                sesi.Ditutup = true;
                _logger.LogInformation(
                    "Verifikasi pairing untuk '{NamaPc}' berhasil (kode sekali pakai, sesi ditutup)", namaPc);
                return new HasilVerifikasi(StatusVerifikasi.Berhasil, sesi.ClientId);
            }

            return KodeSalah(sesi, "kode tidak cocok");
        }
    }

    /// <summary>
    /// Tutup sesi untuk <paramref name="namaPc"/> (batal/cabut). Mengembalikan true bila
    /// ada sesi yang berhasil ditutup.
    /// </summary>
    public bool Tutup(string namaPc)
    {
        ValidasiNamaPc(namaPc);

        lock (_kunci)
        {
            if (!_sesiPerPc.TryGetValue(namaPc, out var sesi))
                return false;
            if (sesi.Ditutup)
                return false;

            sesi.Ditutup = true;
            _logger.LogInformation("Sesi pairing untuk '{NamaPc}' ditutup", namaPc);
            return true;
        }
    }

    /// <summary>
    /// Daftar nama PC yang memiliki sesi aktif (tanpa kode/hash), terurut.
    /// </summary>
    public IReadOnlyList<string> DaftarAktif()
    {
        lock (_kunci)
        {
            var sekarang = _timeProvider.GetUtcNow();
            return _sesiPerPc.Values
                .Where(s => !s.Ditutup && sekarang < s.Kadaluwarsa)
                .Select(s => s.NamaPc)
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToList();
        }
    }

    private static void ValidasiNamaPc(string namaPc)
    {
        if (string.IsNullOrWhiteSpace(namaPc))
            throw new ArgumentException("Nama PC tidak boleh kosong atau hanya spasi.", nameof(namaPc));
    }

    private static bool KodeValid(string? kode)
    {
        if (string.IsNullOrWhiteSpace(kode))
            return false;
        if (kode.Length != PanjangKode)
            return false;
        foreach (var c in kode)
        {
            if (c < '0' || c > '9')
                return false;
        }
        return true;
    }

    private static string GenerateKode()
    {
        var nilai = RandomNumberGenerator.GetInt32(0, 1_000_000);
        return nilai.ToString("D6");
    }

    private static byte[] HashKode(string kode)
    {
        return SHA256.HashData(Encoding.UTF8.GetBytes(kode));
    }

    private static DateTimeOffset AwalJendela(DateTimeOffset sekarang)
    {
        var detik = sekarang.ToUnixTimeSeconds();
        var jendelaDetik = (detik / DurasiJendelaDetik) * DurasiJendelaDetik;
        return DateTimeOffset.FromUnixTimeSeconds(jendelaDetik);
    }

    /// <summary>
    /// Pastikan <paramref name="sesi"/> menyimpan kode untuk jendela waktu sekarang.
    /// Jika jendela sudah berganti, generate kode baru dan simpan hash-nya.
    /// Pemanggil sudah memegang _kunci.
    /// </summary>
    private void PastikanKodeKini(Sesi sesi, DateTimeOffset sekarang)
    {
        var jendelaSekarang = AwalJendela(sekarang);
        if (sesi.MulaiJendela == jendelaSekarang)
            return;

        var kodeBaru = GenerateKode();
        sesi.Kode = kodeBaru;
        sesi.KodeHash = HashKode(kodeBaru);
        sesi.MulaiJendela = jendelaSekarang;
    }

    private HasilVerifikasi KodeSalah(Sesi sesi, string alasan)
    {
        sesi.Percobaan++;
        var percobaan = sesi.Percobaan;
        if (percobaan >= MaksimumPercobaan)
        {
            sesi.Ditutup = true;
            _logger.LogWarning(
                "Verifikasi pairing untuk '{NamaPc}' gagal: {Alasan} (percobaan ke {Percobaan}, sesi ditutup karena melebihi batas)",
                sesi.NamaPc, alasan, percobaan);
        }
        else
        {
            _logger.LogWarning(
                "Verifikasi pairing untuk '{NamaPc}' gagal: {Alasan} (percobaan ke {Percobaan})",
                sesi.NamaPc, alasan, percobaan);
        }

        return new HasilVerifikasi(StatusVerifikasi.KodeSalah, null);
    }
}
