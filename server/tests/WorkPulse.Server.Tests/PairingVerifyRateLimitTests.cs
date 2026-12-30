using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace WorkPulse.Server.Tests;

/// <summary>
/// Tes HTTP rate limit verify pairing (M-1): class TERPISAH dengan fixture
/// sendiri seperti LoginRateLimitTests — 5 kegagalan di sini tidak mengunci
/// aplikasi yang dipakai tes lain, dan sebaliknya. Tes kunci dan tes reset
/// juga dipisah ke dua class (masing-masing fixture sendiri): tes kunci
/// mengakhiri IP dalam keadaan terkunci, dan tanpa pemisah itu tes reset
/// akan gagal karena urutan jalan yang tidak dijamin.
/// </summary>
public class PairingVerifyRateLimitTests : IClassFixture<TestFixture>
{
    private readonly TestFixture _fixture;

    public PairingVerifyRateLimitTests(TestFixture fixture)
    {
        _fixture = fixture;
    }

    private async Task<string> IssueCode(string pcName)
    {
        var issued = await _fixture.HttpClient.PostAsJsonAsync(
            "/admin/pairing/issue", new { pc_name = pcName });
        Assert.Equal(HttpStatusCode.Created, issued.StatusCode);
        using var doc = JsonDocument.Parse(await issued.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("code").GetString()!;
    }

    private static string WrongCode(string code) => code == "000000" ? "111111" : "000000";

    [Fact]
    public async Task LimaKodeSalah_LaluTerkunci_429()
    {
        // Satu sesi mati setelah 3 kode salah — pakai dua sesi untuk 5 gagal.
        var codeA = await IssueCode("pc-rl-a");
        var salahA = WrongCode(codeA);
        for (var i = 0; i < 3; i++)
        {
            var resp = await _fixture.AnonymousHttpClient.PostAsJsonAsync(
                "/pairing/verify", new { pc_name = "pc-rl-a", code = salahA });
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        }

        var codeB = await IssueCode("pc-rl-b");
        var salahB = WrongCode(codeB);
        for (var i = 0; i < 2; i++)
        {
            var resp = await _fixture.AnonymousHttpClient.PostAsJsonAsync(
                "/pairing/verify", new { pc_name = "pc-rl-b", code = salahB });
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        }

        // Percobaan ke-6 — walau kode salah dan sesi masih hidup — terkunci: 429.
        var locked = await _fixture.AnonymousHttpClient.PostAsJsonAsync(
            "/pairing/verify", new { pc_name = "pc-rl-b", code = salahB });
        Assert.Equal((HttpStatusCode)429, locked.StatusCode);
        Assert.True(locked.Headers.Contains("Retry-After"));
        using var doc = JsonDocument.Parse(await locked.Content.ReadAsStringAsync());
        Assert.Equal("WP-AUTH-009", doc.RootElement.GetProperty("code").GetString());
    }
}

/// <summary>
/// Tes reset hitungan gagal saat verify berhasil — class sendiri dengan
/// fixture sendiri (lihat komentar di PairingVerifyRateLimitTests).
/// </summary>
public class PairingVerifyRateLimitResetTests : IClassFixture<TestFixture>
{
    private readonly TestFixture _fixture;

    public PairingVerifyRateLimitResetTests(TestFixture fixture)
    {
        _fixture = fixture;
    }

    private async Task<string> IssueCode(string pcName)
    {
        var issued = await _fixture.HttpClient.PostAsJsonAsync(
            "/admin/pairing/issue", new { pc_name = pcName });
        Assert.Equal(HttpStatusCode.Created, issued.StatusCode);
        using var doc = JsonDocument.Parse(await issued.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("code").GetString()!;
    }

    private static string WrongCode(string code) => code == "000000" ? "111111" : "000000";

    [Fact]
    public async Task VerifyBerhasil_MeresetHitunganGagal()
    {
        // 4 kode salah, lalu verify benar (reset), lalu 5 kode salah lagi
        // harus tetap 400 — baru yang ke-6 setelah reset yang 429.
        var codeA = await IssueCode("pc-rs-a");
        var salahA = WrongCode(codeA);
        for (var i = 0; i < 3; i++)
        {
            var resp = await _fixture.AnonymousHttpClient.PostAsJsonAsync(
                "/pairing/verify", new { pc_name = "pc-rs-a", code = salahA });
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        }

        var codeB = await IssueCode("pc-rs-b");
        var salahB = WrongCode(codeB);
        var oneWrong = await _fixture.AnonymousHttpClient.PostAsJsonAsync(
            "/pairing/verify", new { pc_name = "pc-rs-b", code = salahB });
        Assert.Equal(HttpStatusCode.BadRequest, oneWrong.StatusCode);

        // Verify benar pada sesi B — mereset hitungan IP ini.
        var ok = await _fixture.AnonymousHttpClient.PostAsJsonAsync(
            "/pairing/verify", new { pc_name = "pc-rs-b", code = codeB });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);

        // 5 kode salah setelah reset: semuanya masih 400.
        var codeC = await IssueCode("pc-rs-c");
        var salahC = WrongCode(codeC);
        for (var i = 0; i < 3; i++)
        {
            var resp = await _fixture.AnonymousHttpClient.PostAsJsonAsync(
                "/pairing/verify", new { pc_name = "pc-rs-c", code = salahC });
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        }
        var codeD = await IssueCode("pc-rs-d");
        var salahD = WrongCode(codeD);
        for (var i = 0; i < 2; i++)
        {
            var resp = await _fixture.AnonymousHttpClient.PostAsJsonAsync(
                "/pairing/verify", new { pc_name = "pc-rs-d", code = salahD });
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        }

        // Baru percobaan ke-6 setelah reset yang terkunci.
        var locked = await _fixture.AnonymousHttpClient.PostAsJsonAsync(
            "/pairing/verify", new { pc_name = "pc-rs-d", code = salahD });
        Assert.Equal((HttpStatusCode)429, locked.StatusCode);
    }
}
