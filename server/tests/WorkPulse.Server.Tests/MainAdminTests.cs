using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using WorkPulse.Server.Auth;
using WorkPulse.Server.Storage;
using Xunit;

namespace WorkPulse.Server.Tests;

/// <summary>
/// Tes Tugas B — Admin utama:
/// - kolom is_main_admin / first_login di admin_accounts (+ migrasi DB lama),
/// - SetMainAdmin / GetMainAdmin / EnsureMainAdmin di service + storage,
/// - POST /admin/accounts/set-main hanya oleh Admin utama (403 legacy /
///   admin biasa, 404 target tidak ada) + tantangan kata sandi pemanggil
///   (current_password wajib, salah → 401),
/// - Admin utama tidak bisa dihapus (409), akun terakhir tetap tidak bisa
///   dihapus (409), admin biasa bisa dihapus.
/// Tes HTTP memakai fixture INLINE sendiri supaya tidak merusak fixture
/// class lain (akun dibuat/dihapus di sini).
/// </summary>
public class MainAdminTests
{
    private static string UniqueUsername(string prefix) => $"{prefix}-{Guid.NewGuid():N}".Substring(0, 24);

    private static (SqliteStorage Storage, AdminAccountService Accounts, string Dir) NewService()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"wp-mainadmin-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var storage = new SqliteStorage(Path.Combine(dir, "workpulse.db"));
        return (storage, new AdminAccountService(storage), dir);
    }

    private static void Cleanup((SqliteStorage Storage, AdminAccountService Accounts, string Dir) s)
    {
        try { s.Storage.Dispose(); } catch { }
        try { Directory.Delete(s.Dir, true); } catch { }
    }

    // ================= Service + storage =================

    [Fact]
    public void CreateAccount_NewAccount_IsNotMainAdmin_AndNotFirstLogin()
    {
        var s = NewService();
        try
        {
            var account = s.Accounts.CreateAccount("operator1", "KataSandiOperator123");
            Assert.False(account.IsMainAdmin);
            Assert.False(account.FirstLogin);
            var stored = s.Accounts.GetAccount("operator1");
            Assert.NotNull(stored);
            Assert.False(stored!.IsMainAdmin);
            Assert.False(stored.FirstLogin);
        }
        finally
        {
            Cleanup(s);
        }
    }

    [Fact]
    public void SetMainAdmin_TransfersFlag_AndGetMainAdminReturnsIt()
    {
        var s = NewService();
        try
        {
            s.Accounts.CreateAccount("alice1", "KataSandiAlice123");
            s.Accounts.CreateAccount("bob1", "KataSandiBob123");
            Assert.Null(s.Accounts.GetMainAdmin());

            var main = s.Accounts.SetMainAdmin("alice1");
            Assert.Equal("alice1", main.Username);
            Assert.True(main.IsMainAdmin);
            Assert.Equal("alice1", s.Accounts.GetMainAdmin()?.Username);
            Assert.False(s.Accounts.GetAccount("bob1")!.IsMainAdmin);

            s.Accounts.SetMainAdmin("bob1");
            Assert.Equal("bob1", s.Accounts.GetMainAdmin()?.Username);
            Assert.False(s.Accounts.GetAccount("alice1")!.IsMainAdmin);
            Assert.True(s.Accounts.GetAccount("bob1")!.IsMainAdmin);
        }
        finally
        {
            Cleanup(s);
        }
    }

    [Fact]
    public void SetMainAdmin_UnknownAccount_Throws()
    {
        var s = NewService();
        try
        {
            s.Accounts.CreateAccount("alice1", "KataSandiAlice123");
            Assert.Throws<InvalidOperationException>(() => s.Accounts.SetMainAdmin("tidak-ada"));
            Assert.Null(s.Accounts.GetMainAdmin());
        }
        finally
        {
            Cleanup(s);
        }
    }

    [Fact]
    public void VerifyAccountPassword_CorrectTrue_WrongAndUnknownFalse()
    {
        var s = NewService();
        try
        {
            s.Accounts.CreateAccount("alice1", "KataSandiAlice123");
            Assert.True(s.Accounts.VerifyAccountPassword("alice1", "KataSandiAlice123"));
            // Pencarian nama case-insensitive seperti operasi akun lain.
            Assert.True(s.Accounts.VerifyAccountPassword("ALICE1", "KataSandiAlice123"));
            Assert.False(s.Accounts.VerifyAccountPassword("alice1", "KataSandiSalah123"));
            Assert.False(s.Accounts.VerifyAccountPassword("tidak-ada", "KataSandiAlice123"));
            Assert.False(s.Accounts.VerifyAccountPassword("alice1", ""));
        }
        finally
        {
            Cleanup(s);
        }
    }

    [Fact]
    public void EnsureMainAdmin_PrefersAdminAccount()
    {
        var s = NewService();
        try
        {
            s.Accounts.CreateAccount("operator1", "KataSandiOperator123");
            s.Accounts.CreateAccount("admin", "KataSandiAdmin123");
            var main = s.Accounts.EnsureMainAdmin();
            Assert.NotNull(main);
            Assert.Equal("admin", main!.Username);
            Assert.True(main.IsMainAdmin);
        }
        finally
        {
            Cleanup(s);
        }
    }

    [Fact]
    public void EnsureMainAdmin_ReturnsNull_WhenOnlyNonAdminAccounts()
    {
        var s = NewService();
        try
        {
            // Aturan baru: akun seed "admin"
            // adalah Admin utama; akun lain TIDAK boleh diangkat jadi Admin
            // utama secara diam-diam oleh startup. Bila belum ada Admin
            // utama dan tidak ada akun "admin", jangan tunjuk siapa pun.
            s.Accounts.CreateAccount("zeta9", "KataSandiZeta123");
            s.Accounts.CreateAccount("alpha9", "KataSandiAlpha123");
            Assert.Null(s.Accounts.EnsureMainAdmin());
            Assert.Null(s.Accounts.GetMainAdmin());
            Assert.False(s.Accounts.GetAccount("zeta9")!.IsMainAdmin);
            Assert.False(s.Accounts.GetAccount("alpha9")!.IsMainAdmin);
        }
        finally
        {
            Cleanup(s);
        }
    }

    [Fact]
    public void EnsureMainAdmin_KeepsExistingMain_AndReturnsNull_WhenNoAccounts()
    {
        var s = NewService();
        try
        {
            Assert.Null(s.Accounts.EnsureMainAdmin());
            s.Accounts.CreateAccount("alice1", "KataSandiAlice123");
            s.Accounts.CreateAccount("bob1", "KataSandiBob123");
            s.Accounts.SetMainAdmin("bob1");
            var main = s.Accounts.EnsureMainAdmin();
            Assert.Equal("bob1", main!.Username);
        }
        finally
        {
            Cleanup(s);
        }
    }

    [Fact]
    public void DeleteAccount_MainAdmin_Throws_WithClearMessage()
    {
        var s = NewService();
        try
        {
            s.Accounts.CreateAccount("alice1", "KataSandiAlice123");
            s.Accounts.CreateAccount("bob1", "KataSandiBob123");
            s.Accounts.SetMainAdmin("alice1");
            var ex = Assert.Throws<InvalidOperationException>(() => s.Accounts.DeleteAccount("alice1"));
            Assert.Contains("Admin utama", ex.Message);
            Assert.NotNull(s.Accounts.GetAccount("alice1"));
        }
        finally
        {
            Cleanup(s);
        }
    }

    [Fact]
    public void DeleteAccount_RegularAccount_WhenOthersExist_Succeeds()
    {
        var s = NewService();
        try
        {
            s.Accounts.CreateAccount("alice1", "KataSandiAlice123");
            s.Accounts.CreateAccount("bob1", "KataSandiBob123");
            s.Accounts.SetMainAdmin("alice1");
            Assert.True(s.Accounts.DeleteAccount("bob1"));
            Assert.Null(s.Accounts.GetAccount("bob1"));
        }
        finally
        {
            Cleanup(s);
        }
    }

    [Fact]
    public void DeleteAccount_LastAccount_StillThrows()
    {
        var s = NewService();
        try
        {
            s.Accounts.CreateAccount("only1", "KataSandiOnly123");
            var ex = Assert.Throws<InvalidOperationException>(() => s.Accounts.DeleteAccount("only1"));
            Assert.Contains("terakhir", ex.Message);
        }
        finally
        {
            Cleanup(s);
        }
    }

    [Fact]
    public void ChangePassword_ClearsFirstLogin()
    {
        var s = NewService();
        try
        {
            s.Accounts.CreateAccount("admin", "KataSandiAwal123");
            s.Accounts.SetMainAdmin("admin");
            s.Accounts.ResetMainAdminPassword("KataSandiAwal123");
            Assert.True(s.Accounts.GetAccount("admin")!.FirstLogin);
            s.Accounts.ChangeAccountPassword("admin", "KataSandiAwal123", "KataSandiBaru123");
            Assert.False(s.Accounts.GetAccount("admin")!.FirstLogin);
        }
        finally
        {
            Cleanup(s);
        }
    }

    [Fact]
    public void ResetAccountPassword_ClearsFirstLogin()
    {
        var s = NewService();
        try
        {
            s.Accounts.CreateAccount("admin", "KataSandiAwal123");
            s.Accounts.SetMainAdmin("admin");
            s.Accounts.ResetMainAdminPassword("KataSandiAwal123");
            Assert.True(s.Accounts.GetAccount("admin")!.FirstLogin);
            s.Accounts.ResetAccountPassword("admin", "KataSandiReset123");
            Assert.False(s.Accounts.GetAccount("admin")!.FirstLogin);
            Assert.True(PasswordHasher.Verify("KataSandiReset123", s.Accounts.GetAccount("admin")!.PasswordHash));
        }
        finally
        {
            Cleanup(s);
        }
    }

    [Fact]
    public void MigrateLegacyPassword_PreservesMainAdminFlag_AndClearsFirstLogin()
    {
        var s = NewService();
        try
        {
            s.Accounts.CreateAccount("admin", "KataSandiAwal123");
            s.Accounts.SetMainAdmin("admin");
            var migrated = s.Accounts.MigrateLegacyPassword("admin", "KataSandiMigrasi123");
            Assert.True(migrated.IsMainAdmin);
            Assert.False(migrated.FirstLogin);
            Assert.Equal("admin", s.Accounts.GetMainAdmin()?.Username);
        }
        finally
        {
            Cleanup(s);
        }
    }

    [Fact]
    public void MigrateLegacyPassword_NewAccount_BecomesMainAdmin_WhenNoMainAdmin()
    {
        var s = NewService();
        try
        {
            // Migrasi dari legacy (target default "admin") menjadikan akun
            // itu Admin utama bila belum ada yang lain — akun seed-lah yang
            // menjadi Admin utama, bukan akun lain yang diangkat diam-diam.
            var migrated = s.Accounts.MigrateLegacyPassword("admin", "KataSandiMigrasi123");
            Assert.True(migrated.IsMainAdmin);
            Assert.Equal("admin", s.Accounts.GetMainAdmin()?.Username);
        }
        finally
        {
            Cleanup(s);
        }
    }

    [Fact]
    public void MigrateLegacyPassword_NewAccount_StaysRegular_WhenMainAdminExists()
    {
        var s = NewService();
        try
        {
            s.Accounts.CreateAccount("admin", "KataSandiAwal123");
            s.Accounts.SetMainAdmin("admin");
            Assert.Equal("admin", s.Accounts.GetMainAdmin()?.Username);
            var migrated = s.Accounts.MigrateLegacyPassword("operator1", "KataSandiMigrasi123");
            Assert.False(migrated.IsMainAdmin);
            Assert.Equal("admin", s.Accounts.GetMainAdmin()?.Username);
        }
        finally
        {
            Cleanup(s);
        }
    }

    // ================= Rename akun admin =================

    [Fact]
    public void RenameAccount_Success_PreservesPasswordHashAndTimestamps()
    {
        var s = NewService();
        try
        {
            var created = s.Accounts.CreateAccount("operator1", "KataSandiOperator123");
            var renamed = s.Accounts.RenameAccount("operator1", "operator2");
            Assert.Equal("operator2", renamed.Username);
            Assert.Equal(created.CreatedAt, renamed.CreatedAt);
            Assert.Equal(created.PasswordHash, renamed.PasswordHash);
            Assert.False(renamed.IsMainAdmin);
            Assert.False(renamed.FirstLogin);
            Assert.Null(s.Accounts.GetAccount("operator1"));
            var stored = s.Accounts.GetAccount("operator2");
            Assert.NotNull(stored);
            Assert.True(PasswordHasher.Verify("KataSandiOperator123", stored!.PasswordHash));
        }
        finally
        {
            Cleanup(s);
        }
    }

    [Fact]
    public void RenameAccount_MainAdmin_FlagMovesWithName()
    {
        var s = NewService();
        try
        {
            s.Accounts.CreateAccount("alice1", "KataSandiAlice123");
            s.Accounts.CreateAccount("bob1", "KataSandiBob123");
            s.Accounts.SetMainAdmin("alice1");
            var renamed = s.Accounts.RenameAccount("alice1", "kepala1");
            Assert.True(renamed.IsMainAdmin);
            var main = s.Accounts.GetMainAdmin();
            Assert.NotNull(main);
            Assert.Equal("kepala1", main!.Username);
            Assert.Null(s.Accounts.GetAccount("alice1"));
        }
        finally
        {
            Cleanup(s);
        }
    }

    [Fact]
    public void RenameAccount_UnknownSource_Throws()
    {
        var s = NewService();
        try
        {
            var ex = Assert.Throws<InvalidOperationException>(() => s.Accounts.RenameAccount("tidak-ada", "baru1"));
            Assert.Contains("tidak ditemukan", ex.Message);
        }
        finally
        {
            Cleanup(s);
        }
    }

    [Fact]
    public void RenameAccount_TargetExists_Throws()
    {
        var s = NewService();
        try
        {
            s.Accounts.CreateAccount("alice1", "KataSandiAlice123");
            s.Accounts.CreateAccount("bob1", "KataSandiBob123");
            var ex = Assert.Throws<InvalidOperationException>(() => s.Accounts.RenameAccount("alice1", "bob1"));
            Assert.Contains("sudah ada", ex.Message);
            Assert.NotNull(s.Accounts.GetAccount("alice1"));
            Assert.NotNull(s.Accounts.GetAccount("bob1"));
        }
        finally
        {
            Cleanup(s);
        }
    }

    [Fact]
    public void RenameAccount_InvalidNewName_Throws()
    {
        var s = NewService();
        try
        {
            s.Accounts.CreateAccount("alice1", "KataSandiAlice123");
            Assert.Throws<ArgumentException>(() => s.Accounts.RenameAccount("alice1", "ab"));
            Assert.Throws<ArgumentException>(() => s.Accounts.RenameAccount("alice1", "nama dengan spasi"));
            Assert.NotNull(s.Accounts.GetAccount("alice1"));
        }
        finally
        {
            Cleanup(s);
        }
    }

    [Fact]
    public void RenameAccount_SameName_ReturnsAccountUnchanged()
    {
        var s = NewService();
        try
        {
            var created = s.Accounts.CreateAccount("alice1", "KataSandiAlice123");
            var renamed = s.Accounts.RenameAccount("alice1", "ALICE1");
            Assert.Equal("alice1", renamed.Username);
            Assert.Equal(created.CreatedAt, renamed.CreatedAt);
            Assert.Equal(created.UpdatedAt, renamed.UpdatedAt);
            Assert.NotNull(s.Accounts.GetAccount("alice1"));
        }
        finally
        {
            Cleanup(s);
        }
    }

    [Fact]
    public void Storage_MigratesOldDatabase_AddsColumnsPreservingData()
    {
        // DB lama: tabel admin_accounts TANPA kolom baru (skema sebelum
        // Tugas B). Konstruktor SqliteStorage harus menambah kolom dan
        // TIDAK menghapus baris lama.
        var dir = Path.Combine(Path.GetTempPath(), $"wp-mainadmin-old-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "workpulse.db");
        try
        {
            using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    CREATE TABLE admin_accounts (
                        username TEXT PRIMARY KEY,
                        password_hash TEXT NOT NULL,
                        created_at TEXT NOT NULL,
                        updated_at TEXT NOT NULL
                    );
                    INSERT INTO admin_accounts VALUES (
                        'lama', 'pbkdf2:600000:AAAA:BBBB',
                        '2026-01-01T00:00:00+00:00', '2026-01-01T00:00:00+00:00');";
                cmd.ExecuteNonQuery();
            }

            using var storage = new SqliteStorage(dbPath);
            var account = storage.GetAdminAccount("lama");
            Assert.NotNull(account);
            Assert.Equal("lama", account!.Username);
            Assert.False(account.IsMainAdmin);
            Assert.False(account.FirstLogin);

            storage.UpsertAdminAccount(account with { IsMainAdmin = true, FirstLogin = true });
            var reloaded = storage.GetAdminAccount("lama");
            Assert.True(reloaded!.IsMainAdmin);
            Assert.True(reloaded.FirstLogin);
            Assert.Equal("pbkdf2:600000:AAAA:BBBB", reloaded.PasswordHash);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    // ================= HTTP: POST /admin/accounts/set-main =================

    /// <summary>Fixture inline + dua akun DB; akun pertama dijadikan Admin
    /// utama lewat SetMainAdmin. Kembalikan (fixture, mainUsername).</summary>
    private static async Task<(TestFixture Fixture, string MainUsername, string OtherUsername)> NewFixtureWithMainAdminAsync()
    {
        var fixture = new TestFixture();
        await fixture.InitializeAsync();
        var main = UniqueUsername("utama");
        var other = UniqueUsername("biasa");
        var (cookie, csrf) = await Phase2TestHelpers.LoginAsync(
            fixture.AnonymousHttpClient, fixture.TestAdminPassword);
        using var admin = Phase2TestHelpers.AuthedClient(
            fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);
        var createdMain = await admin.PostAsJsonAsync("/admin/accounts",
            new { username = main, password = "KataSandiUtama123" });
        Assert.Equal(HttpStatusCode.Created, createdMain.StatusCode);
        var createdOther = await admin.PostAsJsonAsync("/admin/accounts",
            new { username = other, password = "KataSandiBiasa123" });
        Assert.Equal(HttpStatusCode.Created, createdOther.StatusCode);
        var accounts = new AdminAccountService(fixture.SqliteStorage);
        var designated = accounts.SetMainAdmin(main);
        Assert.Equal(main, designated.Username);
        return (fixture, main, other);
    }

    private static async Task<(string Cookie, string? Csrf)> LoginDbAsync(TestFixture fixture, string username, string password)
    {
        return await Phase2TestHelpers.LoginAsync(fixture.AnonymousHttpClient, password, username);
    }

    [Fact]
    public async Task SetMainAdmin_ByMainAdmin_Succeeds_AndListShowsNewMain()
    {
        var (fixture, main, other) = await NewFixtureWithMainAdminAsync();
        try
        {
            var (cookie, csrf) = await LoginDbAsync(fixture, main, "KataSandiUtama123");
            using var asMain = Phase2TestHelpers.AuthedClient(
                fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);
            var resp = await asMain.PostAsJsonAsync("/admin/accounts/set-main",
                new { username = other, current_password = "KataSandiUtama123" });
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(other, doc.RootElement.GetProperty("main_admin").GetString());

            var list = await asMain.GetAsync("/admin/accounts");
            var listBody = await list.Content.ReadAsStringAsync();
            using var listDoc = JsonDocument.Parse(listBody);
            foreach (var item in listDoc.RootElement.GetProperty("accounts").EnumerateArray())
            {
                var name = item.GetProperty("username").GetString();
                Assert.True(item.TryGetProperty("is_main_admin", out _), "ListAccounts harus memuat is_main_admin");
                Assert.True(item.TryGetProperty("first_login", out _), "ListAccounts harus memuat first_login");
                if (name == other)
                {
                    Assert.True(item.GetProperty("is_main_admin").GetBoolean());
                }
                if (name == main)
                {
                    Assert.False(item.GetProperty("is_main_admin").GetBoolean());
                }
            }
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task SetMainAdmin_ByRegularAdmin_Returns403_AndMainUnchanged()
    {
        var (fixture, main, other) = await NewFixtureWithMainAdminAsync();
        try
        {
            var (cookie, csrf) = await LoginDbAsync(fixture, other, "KataSandiBiasa123");
            using var asOther = Phase2TestHelpers.AuthedClient(
                fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);
            var resp = await asOther.PostAsJsonAsync("/admin/accounts/set-main",
                new { username = other });
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
            Assert.Contains("WP-AUTH-011", await resp.Content.ReadAsStringAsync());
            Assert.Equal(main, new AdminAccountService(fixture.SqliteStorage).GetMainAdmin()?.Username);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task SetMainAdmin_ByLegacySession_Returns403()
    {
        var (fixture, main, other) = await NewFixtureWithMainAdminAsync();
        try
        {
            var (cookie, csrf) = await Phase2TestHelpers.LoginAsync(
                fixture.AnonymousHttpClient, fixture.TestAdminPassword);
            using var legacy = Phase2TestHelpers.AuthedClient(
                fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);
            var resp = await legacy.PostAsJsonAsync("/admin/accounts/set-main",
                new { username = other });
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
            Assert.Equal(main, new AdminAccountService(fixture.SqliteStorage).GetMainAdmin()?.Username);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task SetMainAdmin_UnknownTarget_Returns404()
    {
        var (fixture, main, _) = await NewFixtureWithMainAdminAsync();
        try
        {
            var (cookie, csrf) = await LoginDbAsync(fixture, main, "KataSandiUtama123");
            using var asMain = Phase2TestHelpers.AuthedClient(
                fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);
            var resp = await asMain.PostAsJsonAsync("/admin/accounts/set-main",
                new { username = "tidak-ada", current_password = "KataSandiUtama123" });
            Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task SetMainAdmin_WrongPassword_Returns401_AndMainUnchanged()
    {
        var (fixture, main, other) = await NewFixtureWithMainAdminAsync();
        try
        {
            var (cookie, csrf) = await LoginDbAsync(fixture, main, "KataSandiUtama123");
            using var asMain = Phase2TestHelpers.AuthedClient(
                fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);
            var resp = await asMain.PostAsJsonAsync("/admin/accounts/set-main",
                new { username = other, current_password = "KataSandiSalah123" });
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
            var body = await resp.Content.ReadAsStringAsync();
            Assert.Contains("WP-AUTH-011", body);
            Assert.Contains("Kata sandi saat ini salah", body);
            Assert.Equal(main, new AdminAccountService(fixture.SqliteStorage).GetMainAdmin()?.Username);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task SetMainAdmin_MissingPassword_Returns400_AndMainUnchanged()
    {
        var (fixture, main, other) = await NewFixtureWithMainAdminAsync();
        try
        {
            var (cookie, csrf) = await LoginDbAsync(fixture, main, "KataSandiUtama123");
            using var asMain = Phase2TestHelpers.AuthedClient(
                fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);
            var missing = await asMain.PostAsJsonAsync("/admin/accounts/set-main",
                new { username = other });
            Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
            Assert.Contains("WP-AUTH-011", await missing.Content.ReadAsStringAsync());

            var empty = await asMain.PostAsJsonAsync("/admin/accounts/set-main",
                new { username = other, current_password = "" });
            Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
            Assert.Contains("WP-AUTH-011", await empty.Content.ReadAsStringAsync());

            Assert.Equal(main, new AdminAccountService(fixture.SqliteStorage).GetMainAdmin()?.Username);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task DeleteAccount_MainAdmin_Returns409_AndRegularDeleteSucceeds()
    {
        var (fixture, main, other) = await NewFixtureWithMainAdminAsync();
        try
        {
            var (cookie, csrf) = await LoginDbAsync(fixture, main, "KataSandiUtama123");
            using var asMain = Phase2TestHelpers.AuthedClient(
                fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);

            var deleteMain = await asMain.PostAsJsonAsync("/admin/accounts/delete",
                new { username = main });
            Assert.Equal(HttpStatusCode.Conflict, deleteMain.StatusCode);
            Assert.Contains("Admin utama", await deleteMain.Content.ReadAsStringAsync());
            Assert.NotNull(new AdminAccountService(fixture.SqliteStorage).GetAccount(main));

            var deleteOther = await asMain.PostAsJsonAsync("/admin/accounts/delete",
                new { username = other });
            Assert.Equal(HttpStatusCode.OK, deleteOther.StatusCode);
            Assert.Null(new AdminAccountService(fixture.SqliteStorage).GetAccount(other));

            // Kini tinggal Admin utama saja → hapus akun terakhir tetap 409.
            var deleteLast = await asMain.PostAsJsonAsync("/admin/accounts/delete",
                new { username = main });
            Assert.Equal(HttpStatusCode.Conflict, deleteLast.StatusCode);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }
}
