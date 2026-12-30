using WorkPulse.Server.Auth;
using Xunit;

namespace WorkPulse.Server.Tests;

/// <summary>
/// Tes unit PairingStore (enrollment PC kode 6 digit). Tanpa fixture, tanpa
/// Thread.Sleep, tanpa I/O. Waktu dikontrol oleh FakeTimeProvider di dalam
/// file ini sehingga setiap tes deterministik.
/// </summary>
public class PairingStoreTests
{
    private sealed class FakeTimeProvider : TimeProvider
    {
        private DateTimeOffset _sekarang;

        public FakeTimeProvider(DateTimeOffset mulai) => _sekarang = mulai;

        public override DateTimeOffset GetUtcNow() => _sekarang;

        public void Maju(TimeSpan jumlah) => _sekarang = _sekarang.Add(jumlah);
    }

    private static readonly DateTimeOffset Awal = new(2026, 12, 28, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Issue_MengembalikanKode6Digit_DanClientIdGuid_DanExpiry5Menit()
    {
        var waktu = new FakeTimeProvider(Awal);
        var store = new PairingStore(waktu);

        var hasil = store.Terbit("pc-01");

        Assert.NotEqual(Guid.Empty, hasil.ClientId);
        Assert.Matches(@"^\d{6}$", hasil.Kode);
        Assert.Equal(Awal.AddMinutes(5), hasil.Kadaluwarsa);
    }

    [Fact]
    public void Verify_KodeBenar_Berhasil_DanSesiDitutup()
    {
        var waktu = new FakeTimeProvider(Awal);
        var store = new PairingStore(waktu);

        var hasil = store.Terbit("pc-01");

        var verifikasi = store.Verifikasi("pc-01", hasil.Kode);
        Assert.Equal(PairingStore.StatusVerifikasi.Berhasil, verifikasi.Hasil);
        Assert.Equal(hasil.ClientId, verifikasi.ClientId);

        // Kode sekali pakai: verifikasi ulang yang sama -> NotFound (sesi ditutup).
        var ulang = store.Verifikasi("pc-01", hasil.Kode);
        Assert.Equal(PairingStore.StatusVerifikasi.TidakDitemukan, ulang.Hasil);
    }

    [Fact]
    public void Verify_KodeSalah_WrongCode_DanPercobaanNaik_HinggaSesiMati()
    {
        var waktu = new FakeTimeProvider(Awal);
        var store = new PairingStore(waktu);
        store.Terbit("pc-01");

        var v1 = store.Verifikasi("pc-01", "000000");
        Assert.Equal(PairingStore.StatusVerifikasi.KodeSalah, v1.Hasil);

        var v2 = store.Verifikasi("pc-01", "111111");
        Assert.Equal(PairingStore.StatusVerifikasi.KodeSalah, v2.Hasil);

        // Percobaan ke-3: sesi mati.
        var v3 = store.Verifikasi("pc-01", "222222");
        Assert.Equal(PairingStore.StatusVerifikasi.KodeSalah, v3.Hasil);

        // Sesi sudah mati: verifikasi berikutnya -> NotFound.
        var v4 = store.Verifikasi("pc-01", "333333");
        Assert.Equal(PairingStore.StatusVerifikasi.TidakDitemukan, v4.Hasil);
    }

    [Fact]
    public void Verify_KodeLamaSetelahRotasi_WrongCode_DanKodeBaruBerhasil()
    {
        var waktu = new FakeTimeProvider(Awal);
        var store = new PairingStore(waktu);
        var hasil = store.Terbit("pc-01");
        var kodeLama = hasil.Kode;

        // Maju 31 detik -> jendela 30 detik berganti, kode baru digenerate.
        waktu.Maju(TimeSpan.FromSeconds(31));

        // Kode lama tidak cocok lagi.
        var vLama = store.Verifikasi("pc-01", kodeLama);
        Assert.Equal(PairingStore.StatusVerifikasi.KodeSalah, vLama.Hasil);

        // Kode baru dari CurrentCode cocok.
        var sekarang = store.KodeSekarang("pc-01");
        Assert.NotNull(sekarang);
        Assert.NotEqual(kodeLama, sekarang!.Kode);

        var vBaru = store.Verifikasi("pc-01", sekarang.Kode);
        Assert.Equal(PairingStore.StatusVerifikasi.Berhasil, vBaru.Hasil);
        Assert.Equal(hasil.ClientId, vBaru.ClientId);
    }

    [Fact]
    public void Verify_SesiKedaluwarsa_Expired()
    {
        var waktu = new FakeTimeProvider(Awal);
        var store = new PairingStore(waktu);
        var hasil = store.Terbit("pc-01");

        // Maju 5 menit + 1 detik -> sesi kedaluwarsa.
        waktu.Maju(TimeSpan.FromMinutes(5).Add(TimeSpan.FromSeconds(1)));

        var v = store.Verifikasi("pc-01", hasil.Kode);
        Assert.Equal(PairingStore.StatusVerifikasi.Kadaluwarsa, v.Hasil);
    }

    [Fact]
    public void IssueUlang_NamaSama_KodeLamaMati_DanKodeBaruBerlaku()
    {
        var waktu = new FakeTimeProvider(Awal);
        var store = new PairingStore(waktu);

        var hasil1 = store.Terbit("pc-01");
        var kodeLama = hasil1.Kode;

        // Issue ulang sama nama -> sesi lama ditutup, kode baru.
        var hasil2 = store.Terbit("pc-01");
        Assert.NotEqual(hasil1.ClientId, hasil2.ClientId);
        Assert.NotEqual(kodeLama, hasil2.Kode);

        // Kode lama -> WrongCode (dicocokkan ke sesi baru yang beda hash).
        var vLama = store.Verifikasi("pc-01", kodeLama);
        Assert.Equal(PairingStore.StatusVerifikasi.KodeSalah, vLama.Hasil);

        // Kode baru berlaku.
        var vBaru = store.Verifikasi("pc-01", hasil2.Kode);
        Assert.Equal(PairingStore.StatusVerifikasi.Berhasil, vBaru.Hasil);
        Assert.Equal(hasil2.ClientId, vBaru.ClientId);
    }

    [Fact]
    public void DuaPcBerdasarkanNama_SesiIndependen()
    {
        var waktu = new FakeTimeProvider(Awal);
        var store = new PairingStore(waktu);

        var kodeA = store.Terbit("pc-a").Kode;
        var kodeB = store.Terbit("pc-b").Kode;

        // Kode B tidak berlaku untuk pc-a.
        Assert.Equal(PairingStore.StatusVerifikasi.KodeSalah, store.Verifikasi("pc-a", kodeB).Hasil);

        // Kode masing-masing berlaku pada PCnya sendiri.
        Assert.Equal(PairingStore.StatusVerifikasi.Berhasil, store.Verifikasi("pc-a", kodeA).Hasil);
        Assert.Equal(PairingStore.StatusVerifikasi.Berhasil, store.Verifikasi("pc-b", kodeB).Hasil);
    }

    [Fact]
    public void Issue_NamaKosong_ArgumentException()
    {
        var store = new PairingStore(new FakeTimeProvider(Awal));

        Assert.Throws<ArgumentException>(() => store.Terbit(string.Empty));
        Assert.Throws<ArgumentException>(() => store.Terbit("   "));
        Assert.Throws<ArgumentException>(() => store.Terbit(null!));
    }

    [Fact]
    public void KodeSekarang_TanpaSesi_Null()
    {
        var store = new PairingStore(new FakeTimeProvider(Awal));
        Assert.Null(store.KodeSekarang("tidak-ada"));
    }

    [Fact]
    public void PercobaanLintasRotasi_DuaSalah_BaruSatuSalah_SesiMati()
    {
        var waktu = new FakeTimeProvider(Awal);
        var store = new PairingStore(waktu);
        store.Terbit("pc-01");

        // 2 salah pada jendela awal.
        Assert.Equal(PairingStore.StatusVerifikasi.KodeSalah, store.Verifikasi("pc-01", "000000").Hasil);
        Assert.Equal(PairingStore.StatusVerifikasi.KodeSalah, store.Verifikasi("pc-01", "111111").Hasil);

        // Maju 31 detik -> jendela baru (percobaan dihitung lintas rotasi).
        waktu.Maju(TimeSpan.FromSeconds(31));

        // 1 salah lagi -> total 3 percobaan, sesi mati.
        Assert.Equal(PairingStore.StatusVerifikasi.KodeSalah, store.Verifikasi("pc-01", "222222").Hasil);

        // Sesi mati: verifikasi berikutnya -> NotFound.
        Assert.Equal(PairingStore.StatusVerifikasi.TidakDitemukan, store.Verifikasi("pc-01", "333333").Hasil);
    }
}
