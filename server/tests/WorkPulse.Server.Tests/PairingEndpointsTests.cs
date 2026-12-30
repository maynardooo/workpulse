using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace WorkPulse.Server.Tests;

/// <summary>
/// Tes HTTP endpoint pairing (slice 2): issue/current/list/close di balik
/// sesi admin + CSRF, verify publik tanpa sesi. Tiap tes memakai nama PC
/// unik supaya tidak saling mengganggu (fixture dipakai bersama satu class).
/// </summary>
public class PairingEndpointsTests : IClassFixture<TestFixture>
{
    private readonly TestFixture _fixture;

    public PairingEndpointsTests(TestFixture fixture)
    {
        _fixture = fixture;
    }

    private static async Task<JsonDocument> ReadJson(HttpResponseMessage resp)
    {
        return JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
    }

    private static string Str(JsonElement root, string name)
        => root.GetProperty(name).GetString()!;

    [Fact]
    public async Task Issue_TanpaLogin_401()
    {
        var resp = await _fixture.AnonymousHttpClient.PostAsJsonAsync(
            "/admin/pairing/issue", new { pc_name = "pc-401" });
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
    }

    [Fact]
    public async Task Issue_DenganLogin_201_Kode6Digit()
    {
        var resp = await _fixture.HttpClient.PostAsJsonAsync(
            "/admin/pairing/issue", new { pc_name = "pc-201" });
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);

        using var doc = await ReadJson(resp);
        Assert.Equal("pc-201", Str(doc.RootElement, "pc_name"));
        Assert.Matches(@"^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$",
            Str(doc.RootElement, "client_id"));
        Assert.Matches(@"^\d{6}$", Str(doc.RootElement, "code"));
        var expires = DateTimeOffset.Parse(Str(doc.RootElement, "expires_at"));
        Assert.True(expires > DateTimeOffset.UtcNow.AddMinutes(4));
        Assert.True(expires <= DateTimeOffset.UtcNow.AddMinutes(5).AddSeconds(5));
        var secondsLeft = doc.RootElement.GetProperty("seconds_left").GetInt32();
        Assert.InRange(secondsLeft, 0, 30);
    }

    [Fact]
    public async Task Issue_NamaKosong_400()
    {
        var resp = await _fixture.HttpClient.PostAsJsonAsync(
            "/admin/pairing/issue", new { pc_name = "   " });
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        using var doc = await ReadJson(resp);
        Assert.Equal("WP-PAIR-001", Str(doc.RootElement, "code"));
    }

    [Fact]
    public async Task Issue_NamaSamaSesiAktif_409()
    {
        var first = await _fixture.HttpClient.PostAsJsonAsync(
            "/admin/pairing/issue", new { pc_name = "pc-409a" });
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);

        var second = await _fixture.HttpClient.PostAsJsonAsync(
            "/admin/pairing/issue", new { pc_name = "pc-409a" });
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
    }

    [Fact]
    public async Task Current_DenganLogin_200_KodeSama()
    {
        var issued = await _fixture.HttpClient.PostAsJsonAsync(
            "/admin/pairing/issue", new { pc_name = "pc-200" });
        Assert.Equal(HttpStatusCode.Created, issued.StatusCode);
        string code;
        using (var doc = await ReadJson(issued))
            code = Str(doc.RootElement, "code");

        var resp = await _fixture.HttpClient.GetAsync("/admin/pairing/pc-200");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var current = await ReadJson(resp);
        Assert.Equal(code, Str(current.RootElement, "code"));
        Assert.InRange(current.RootElement.GetProperty("seconds_left").GetInt32(), 0, 30);
    }

    [Fact]
    public async Task Current_TanpaLogin_401_Dan_TanpaSesi_404()
    {
        var anon = await _fixture.AnonymousHttpClient.GetAsync("/admin/pairing/pc-404");
        Assert.Equal(HttpStatusCode.Unauthorized, anon.StatusCode);

        var missing = await _fixture.HttpClient.GetAsync("/admin/pairing/pc-tidak-ada");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task List_MemuatSesiAktif()
    {
        await _fixture.HttpClient.PostAsJsonAsync(
            "/admin/pairing/issue", new { pc_name = "pc-list" });

        var resp = await _fixture.HttpClient.GetAsync("/admin/pairing");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = await ReadJson(resp);
        var names = doc.RootElement.GetProperty("sessions").EnumerateArray()
            .Select(s => s.GetProperty("pc_name").GetString()).ToList();
        Assert.Contains("pc-list", names);
    }

    [Fact]
    public async Task Verify_KodeBenar_200_TokenBerfungsi()
    {
        var issued = await _fixture.HttpClient.PostAsJsonAsync(
            "/admin/pairing/issue", new { pc_name = "pc-ok" });
        Assert.Equal(HttpStatusCode.Created, issued.StatusCode);
        string code;
        string clientId;
        using (var doc = await ReadJson(issued))
        {
            code = Str(doc.RootElement, "code");
            clientId = Str(doc.RootElement, "client_id");
        }

        // Verify publik (tanpa cookie admin).
        var verify = await _fixture.AnonymousHttpClient.PostAsJsonAsync(
            "/pairing/verify", new { pc_name = "pc-ok", code });
        Assert.Equal(HttpStatusCode.OK, verify.StatusCode);
        string token;
        using (var doc = await ReadJson(verify))
        {
            Assert.Equal(clientId, Str(doc.RootElement, "client_id"));
            token = Str(doc.RootElement, "token");
        }
        Assert.Matches(@"^[0-9a-f]{64}$", token);

        // Client terdaftar: muncul di /admin/tokens dan tokennya valid
        // untuk GET /clients/{id}/config (Bearer).
        var tokens = await _fixture.HttpClient.GetAsync("/admin/tokens");
        using (var doc = await ReadJson(tokens))
        {
            var ids = doc.RootElement.GetProperty("clients").EnumerateArray()
                .Select(e => e.GetString()).ToList();
            Assert.Contains(clientId, ids);
        }

        using var configClient = new HttpClient { BaseAddress = _fixture.AnonymousHttpClient.BaseAddress };
        configClient.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        var config = await configClient.GetAsync($"/clients/{clientId}/config");
        Assert.Equal(HttpStatusCode.OK, config.StatusCode);
    }

    [Fact]
    public async Task Verify_KodeBenar_KeduaKali_404_SekaliPakai()
    {
        var issued = await _fixture.HttpClient.PostAsJsonAsync(
            "/admin/pairing/issue", new { pc_name = "pc-sekali" });
        string code;
        using (var doc = await ReadJson(issued))
            code = Str(doc.RootElement, "code");

        var first = await _fixture.AnonymousHttpClient.PostAsJsonAsync(
            "/pairing/verify", new { pc_name = "pc-sekali", code });
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        var second = await _fixture.AnonymousHttpClient.PostAsJsonAsync(
            "/pairing/verify", new { pc_name = "pc-sekali", code });
        Assert.Equal(HttpStatusCode.NotFound, second.StatusCode);
    }

    [Fact]
    public async Task Verify_KodeSalah_TigaKali_SesiMati()
    {
        var issued = await _fixture.HttpClient.PostAsJsonAsync(
            "/admin/pairing/issue", new { pc_name = "pc-salah" });
        string code;
        using (var doc = await ReadJson(issued))
            code = Str(doc.RootElement, "code");
        // Kode yang pasti salah (bukan kode yang diterbitkan).
        var salah = code == "000000" ? "111111" : "000000";

        for (var i = 0; i < 3; i++)
        {
            var resp = await _fixture.AnonymousHttpClient.PostAsJsonAsync(
                "/pairing/verify", new { pc_name = "pc-salah", code = salah });
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
            using var doc = await ReadJson(resp);
            Assert.Equal("wrong_code", Str(doc.RootElement, "reason"));
        }

        // Sesi mati setelah 3 percobaan: verify berikutnya 404.
        var dead = await _fixture.AnonymousHttpClient.PostAsJsonAsync(
            "/pairing/verify", new { pc_name = "pc-salah", code = salah });
        Assert.Equal(HttpStatusCode.NotFound, dead.StatusCode);
    }

    [Fact]
    public async Task Verify_NamaTidakAda_404()
    {
        var resp = await _fixture.AnonymousHttpClient.PostAsJsonAsync(
            "/pairing/verify", new { pc_name = "pc-hantu", code = "123456" });
        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        using var doc = await ReadJson(resp);
        Assert.Equal("not_found", Str(doc.RootElement, "reason"));
    }

    [Fact]
    public async Task Close_Sesi_200_DanCurrent_404_SertaAudit()
    {
        await _fixture.HttpClient.PostAsJsonAsync(
            "/admin/pairing/issue", new { pc_name = "pc-tutup" });

        var close = await _fixture.HttpClient.PostAsJsonAsync(
            "/admin/pairing/close", new { pc_name = "pc-tutup" });
        Assert.Equal(HttpStatusCode.OK, close.StatusCode);

        var current = await _fixture.HttpClient.GetAsync("/admin/pairing/pc-tutup");
        Assert.Equal(HttpStatusCode.NotFound, current.StatusCode);

        var entries = _fixture.SqliteStorage.ListAuditEntries(200);
        Assert.Contains(entries, e => e.Action.Contains("membatalkan sesi pairing untuk pc-tutup"));
    }

    [Fact]
    public async Task Issue_NamaSudahTerdaftar_409()
    {
        var issued = await _fixture.HttpClient.PostAsJsonAsync(
            "/admin/pairing/issue", new { pc_name = "pc-daftar" });
        string code;
        using (var doc = await ReadJson(issued))
            code = Str(doc.RootElement, "code");

        var verify = await _fixture.AnonymousHttpClient.PostAsJsonAsync(
            "/pairing/verify", new { pc_name = "pc-daftar", code });
        Assert.Equal(HttpStatusCode.OK, verify.StatusCode);

        // Nama sudah dipakai PC terdaftar -> issue lagi ditolak.
        var again = await _fixture.HttpClient.PostAsJsonAsync(
            "/admin/pairing/issue", new { pc_name = "pc-daftar" });
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
    }

    [Fact]
    public async Task Tokens_MemuatNama_SetelahVerify_DanHilang_SetelahRevoke()
    {
        var issued = await _fixture.HttpClient.PostAsJsonAsync(
            "/admin/pairing/issue", new { pc_name = "pc-nama" });
        string code;
        string clientId;
        using (var doc = await ReadJson(issued))
        {
            code = Str(doc.RootElement, "code");
            clientId = Str(doc.RootElement, "client_id");
        }

        var verify = await _fixture.AnonymousHttpClient.PostAsJsonAsync(
            "/pairing/verify", new { pc_name = "pc-nama", code });
        Assert.Equal(HttpStatusCode.OK, verify.StatusCode);

        var tokens = await _fixture.HttpClient.GetAsync("/admin/tokens");
        using (var doc = await ReadJson(tokens))
        {
            var names = doc.RootElement.GetProperty("names").EnumerateArray()
                .Select(n => (pc_name: n.GetProperty("pc_name").GetString(),
                    client_id: n.GetProperty("client_id").GetString())).ToList();
            Assert.Contains(("pc-nama", clientId), names);
        }

        var revoke = await _fixture.HttpClient.PostAsJsonAsync(
            "/admin/tokens/revoke", new { client_id = clientId });
        Assert.Equal(HttpStatusCode.OK, revoke.StatusCode);

        var tokens2 = await _fixture.HttpClient.GetAsync("/admin/tokens");
        using (var doc = await ReadJson(tokens2))
        {
            var names = doc.RootElement.GetProperty("names").EnumerateArray()
                .Select(n => n.GetProperty("pc_name").GetString()).ToList();
            Assert.DoesNotContain("pc-nama", names);
        }
    }

    [Fact]
    public async Task Audit_Issue_Dan_VerifyGagal_Tercatat_TanpaNilaiKode()
    {
        var issued = await _fixture.HttpClient.PostAsJsonAsync(
            "/admin/pairing/issue", new { pc_name = "pc-audit" });
        string code;
        using (var doc = await ReadJson(issued))
            code = Str(doc.RootElement, "code");
        var salah = code == "999999" ? "888888" : "999999";

        await _fixture.AnonymousHttpClient.PostAsJsonAsync(
            "/pairing/verify", new { pc_name = "pc-audit", code = salah });

        var entries = _fixture.SqliteStorage.ListAuditEntries(200);
        Assert.Contains(entries, e => e.Action.Contains("menerbitkan sesi pairing untuk pc-audit"));
        Assert.Contains(entries, e => e.Action.Contains("percobaan pairing PC pc-audit gagal"));
        // Nilai kode tidak boleh tercatat di audit mana pun.
        Assert.DoesNotContain(entries, e => e.Action.Contains(code));
    }
}
