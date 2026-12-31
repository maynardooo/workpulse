using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using WorkPulse.Server.Auth;
using WorkPulse.Server.Storage;
using Xunit;

namespace WorkPulse.Server.Tests;

/// <summary>
/// Tes setup akun admin pertama (POST /login/setup) — instalasi baru:
/// - hanya berhasil bila BELUM ADA akun admin sama sekali (bila sudah ada
///   -&gt; 409),
/// - akun hasil setup adalah Admin utama dengan FirstLogin=false (tidak kena
///   enforcement ganti-kata-sandi WP-AUTH-012),
/// - setup langsung membuat sesi (respons sama seperti POST /login),
/// - GET /login/first-login: needs_setup true sebelum setup, false sesudahnya.
/// Setup terjadi SEKALI saja: satu-satunya jalan form setup muncul lagi
/// adalah DB dihapus total (install baru dari nol).
/// </summary>
public class SetupTests
{
    private static (SqliteStorage Storage, AdminAccountService Accounts, string Dir) NewService()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"wp-setup-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var storage = new SqliteStorage(Path.Combine(dir, "workpulse.db"));
        return (storage, new AdminAccountService(storage), dir);
    }

    private static void Cleanup((SqliteStorage Storage, AdminAccountService Accounts, string Dir) s)
    {
        try { s.Storage.Dispose(); } catch { }
        try { Directory.Delete(s.Dir, true); } catch { }
    }

    // ================= Service: CreateFirstMainAdmin =================

    [Fact]
    public void CreateFirstMainAdmin_CreatesMainAdminFirstLoginFalse_WhenNoAccounts()
    {
        var s = NewService();
        try
        {
            var created = s.Accounts.CreateFirstMainAdmin("admin", "KataSandiSetup123");
            Assert.Equal("admin", created.Username);
            Assert.True(created.IsMainAdmin);
            Assert.False(created.FirstLogin);
            Assert.True(PasswordHasher.Verify("KataSandiSetup123", created.PasswordHash));
            Assert.Equal("admin", s.Accounts.GetMainAdmin()?.Username);
        }
        finally
        {
            Cleanup(s);
        }
    }

    [Fact]
    public void CreateFirstMainAdmin_Throws_WhenAccountsExist()
    {
        var s = NewService();
        try
        {
            s.Accounts.CreateAccount("operator1", "KataSandiOperator123");
            var ex = Assert.Throws<InvalidOperationException>(() => s.Accounts.CreateFirstMainAdmin("admin", "KataSandiSetup123"));
            Assert.Contains("sudah ada", ex.Message);
            Assert.Null(s.Accounts.GetAccount("admin"));
        }
        finally
        {
            Cleanup(s);
        }
    }

    [Fact]
    public void CreateFirstMainAdmin_ValidatesUsernameAndPassword()
    {
        var s = NewService();
        try
        {
            Assert.Throws<ArgumentException>(() => s.Accounts.CreateFirstMainAdmin("ad", "KataSandiSetup123"));
            Assert.Throws<ArgumentException>(() => s.Accounts.CreateFirstMainAdmin("admin", "pendek"));
            Assert.Empty(s.Accounts.ListAccounts());
        }
        finally
        {
            Cleanup(s);
        }
    }

    [Fact]
    public void CreateFirstMainAdmin_NormalizesUsername()
    {
        var s = NewService();
        try
        {
            var created = s.Accounts.CreateFirstMainAdmin("AdminUtama", "KataSandiSetup123");
            Assert.Equal("adminutama", created.Username);
        }
        finally
        {
            Cleanup(s);
        }
    }

    // ================= HTTP: POST /login/setup =================

    [Fact]
    public async Task Setup_CreatesMainAdmin_AndLogsIn_WhenNoAccounts()
    {
        var fixture = new TestFixture();
        await fixture.InitializeAsync();
        try
        {
            // Instalasi baru: tidak ada kredensial legacy aktif.
            new AdminAccountService(fixture.SqliteStorage).DisableLegacyLogin();
            // Sanity: belum ada akun -> needs_setup true.
            using var anon = new HttpClient { BaseAddress = fixture.AnonymousHttpClient.BaseAddress };
            var first = await anon.GetAsync("/login/first-login");
            using (var d = JsonDocument.Parse(await first.Content.ReadAsStringAsync()))
            {
                Assert.True(d.RootElement.GetProperty("needs_setup").GetBoolean());
            }

            // Setup: akun dibuat + sesi langsung dibuat.
            var resp = await anon.PostAsJsonAsync("/login/setup", new { username = "admin", password = "KataSandiSetup123" });
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.True(resp.Headers.TryGetValues("Set-Cookie", out _));
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("admin", doc.RootElement.GetProperty("username").GetString());
            Assert.False(doc.RootElement.GetProperty("requires_password_change").GetBoolean());
            Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("csrfToken").GetString()));

            // Akun hasil setup: Admin utama, FirstLogin=false.
            var accounts = new AdminAccountService(fixture.SqliteStorage);
            var account = accounts.GetAccount("admin");
            Assert.NotNull(account);
            Assert.True(account!.IsMainAdmin);
            Assert.False(account.FirstLogin);

            // Sesudah setup: needs_setup false — form setup tidak muncul lagi.
            var firstAfter = await anon.GetAsync("/login/first-login");
            using var docAfter = JsonDocument.Parse(await firstAfter.Content.ReadAsStringAsync());
            Assert.False(docAfter.RootElement.GetProperty("needs_setup").GetBoolean());

            // Sesi hasil setup bisa membuka dashboard (tidak kena WP-AUTH-012).
            var setCookie = Assert.Single(resp.Headers.GetValues("Set-Cookie"));
            var csrf = doc.RootElement.GetProperty("csrfToken").GetString();
            using var session = Phase2TestHelpers.AuthedClient(
                fixture.AnonymousHttpClient.BaseAddress, setCookie.Split(';')[0], csrf);
            Assert.Equal(HttpStatusCode.OK, (await session.GetAsync("/clients")).StatusCode);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task Setup_ReturnsConflict_WhenAccountsExist()
    {
        var fixture = new TestFixture();
        await fixture.InitializeAsync();
        try
        {
            var accounts = new AdminAccountService(fixture.SqliteStorage);
            accounts.CreateAccount("operator1", "KataSandiOperator123");
            using var anon = new HttpClient { BaseAddress = fixture.AnonymousHttpClient.BaseAddress };
            var resp = await anon.PostAsJsonAsync("/login/setup", new { username = "admin", password = "KataSandiSetup123" });
            Assert.Equal(HttpStatusCode.Conflict, resp.StatusCode);
            Assert.Null(accounts.GetAccount("admin"));
            // needs_setup tetap false.
            var first = await anon.GetAsync("/login/first-login");
            using var doc = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
            Assert.False(doc.RootElement.GetProperty("needs_setup").GetBoolean());
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task Setup_ReturnsBadRequest_WhenInputInvalid()
    {
        var fixture = new TestFixture();
        await fixture.InitializeAsync();
        try
        {
            new AdminAccountService(fixture.SqliteStorage).DisableLegacyLogin();
            using var anon = new HttpClient { BaseAddress = fixture.AnonymousHttpClient.BaseAddress };
            // Kata sandi terlalu pendek.
            var shortPw = await anon.PostAsJsonAsync("/login/setup", new { username = "admin", password = "pendek" });
            Assert.Equal(HttpStatusCode.BadRequest, shortPw.StatusCode);
            // Nama terlalu pendek.
            var shortUser = await anon.PostAsJsonAsync("/login/setup", new { username = "ad", password = "KataSandiSetup123" });
            Assert.Equal(HttpStatusCode.BadRequest, shortUser.StatusCode);
            // Field hilang.
            var missing = await anon.PostAsJsonAsync("/login/setup", new { username = "admin" });
            Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
            // Tidak ada akun yang dibuat; setup tetap tersedia.
            var first = await anon.GetAsync("/login/first-login");
            using var doc = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("needs_setup").GetBoolean());
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task Setup_SecondAttempt_ReturnsConflict_AfterFirstSucceeds()
    {
        // Setup sekali saja: percobaan kedua (bahkan dengan nama lain)
        // ditolak 409 — tidak ada lagi layar setup sesudahnya.
        var fixture = new TestFixture();
        await fixture.InitializeAsync();
        try
        {
            new AdminAccountService(fixture.SqliteStorage).DisableLegacyLogin();
            using var anon = new HttpClient { BaseAddress = fixture.AnonymousHttpClient.BaseAddress };
            var first = await anon.PostAsJsonAsync("/login/setup", new { username = "admin", password = "KataSandiSetup123" });
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            var second = await anon.PostAsJsonAsync("/login/setup", new { username = "admin2", password = "KataSandiSetup123" });
            Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
            var accounts = new AdminAccountService(fixture.SqliteStorage);
            Assert.Null(accounts.GetAccount("admin2"));
            Assert.Single(accounts.ListAccounts());
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }
}

