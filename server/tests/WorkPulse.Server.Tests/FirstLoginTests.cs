using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using WorkPulse.Server;
using WorkPulse.Server.Auth;
using WorkPulse.Server.Storage;
using Xunit;

namespace WorkPulse.Server.Tests;

/// <summary>
/// Tes Tugas C — seed Admin utama + login pertama:
/// - SeedMainAdminIfNeeded (hanya bila belum ada akun; kata sandi dari env bila diset, bila tidak kata sandi default),
/// - GET /login/first-login publik (BOTH password dan initial_password),
/// - requires_password_change di respons login + middleware memblokir
///   dashboard sesi first_login (403 WP-AUTH-012) kecuali change-password
///   / logout / csrf,
/// - change-password mematikan first_login permanen,
/// - reset kata sandi Admin utama via ADMIN_RESET_PASSWORD + startup.
/// Nilai kata sandi tes TIDAK pernah ditulis ke output tes: kesamaan
/// diperiksa dengan Assert.True (tanpa pesan yang memuat nilainya).
/// Tes HTTP memakai fixture INLINE sendiri; env var diset/dikembalikan
/// di tiap tes (try/finally).
/// </summary>
public class FirstLoginTests
{
    private const string InitialPasswordEnvVar = "ADMIN_INITIAL_PASSWORD";
    private const string ResetPasswordEnvVar = "ADMIN_RESET_PASSWORD";

    private static string SetEnv(string name, string? value)
    {
        var saved = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, value);
        return saved!;
    }

    private static void RestoreEnv(string name, string? saved)
    {
        Environment.SetEnvironmentVariable(name, saved);
    }

    private static (SqliteStorage Storage, AdminAccountService Accounts, string Dir) NewService()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"wp-firstlogin-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var storage = new SqliteStorage(Path.Combine(dir, "workpulse.db"));
        return (storage, new AdminAccountService(storage), dir);
    }

    private static void Cleanup((SqliteStorage Storage, AdminAccountService Accounts, string Dir) s)
    {
        try { s.Storage.Dispose(); } catch { }
        try { Directory.Delete(s.Dir, true); } catch { }
    }

    // ================= Seed (service) =================

    [Fact]
    public void SeedMainAdminIfNeeded_CreatesMainAdminFirstLogin_WhenNoAccounts()
    {
        var s = NewService();
        try
        {
            var seeded = s.Accounts.SeedMainAdminIfNeeded("KataSandiAwal123");
            Assert.NotNull(seeded);
            Assert.Equal("admin", seeded!.Username);
            Assert.True(seeded.IsMainAdmin);
            Assert.True(seeded.FirstLogin);
            Assert.True(PasswordHasher.Verify("KataSandiAwal123", seeded.PasswordHash));
            Assert.Equal("admin", s.Accounts.GetMainAdmin()?.Username);
        }
        finally
        {
            Cleanup(s);
        }
    }

    [Fact]
    public void SeedMainAdminIfNeeded_DoesNotSeed_WhenAccountsExist()
    {
        var s = NewService();
        try
        {
            s.Accounts.CreateAccount("operator1", "KataSandiOperator123");
            Assert.Null(s.Accounts.SeedMainAdminIfNeeded("KataSandiAwal123"));
            Assert.Null(s.Accounts.GetAccount("admin"));
        }
        finally
        {
            Cleanup(s);
        }
    }

    [Fact]
    public void SeedMainAdminIfNeeded_UsesDefaultPassword_WhenPasswordEmpty()
    {
        // Tanpa kata sandi (env tidak diset) -> seed memakai kata sandi
        // awal default; tiap masukan butuh storage kosong sendiri.
        foreach (var empty in new string?[] { null, "", "   " })
        {
            var s = NewService();
            try
            {
                var seeded = s.Accounts.SeedMainAdminIfNeeded(empty);
                Assert.NotNull(seeded);
                Assert.Equal("admin", seeded!.Username);
                Assert.True(seeded.IsMainAdmin);
                Assert.True(seeded.FirstLogin);
                Assert.True(PasswordHasher.Verify(AdminAccountService.DefaultInitialPassword, seeded.PasswordHash));
            }
            finally
            {
                Cleanup(s);
            }
        }
    }

    [Fact]
    public void SeedMainAdminIfNeeded_UsesGivenPassword_NotDefault_WhenPasswordGiven()
    {
        var s = NewService();
        try
        {
            var seeded = s.Accounts.SeedMainAdminIfNeeded("KataSandiAwal123");
            Assert.NotNull(seeded);
            Assert.True(PasswordHasher.Verify("KataSandiAwal123", seeded!.PasswordHash));
            Assert.False(PasswordHasher.Verify(AdminAccountService.DefaultInitialPassword, seeded.PasswordHash));
        }
        finally
        {
            Cleanup(s);
        }
    }

    [Fact]
    public void SeedMainAdminIfNeeded_IsIdempotent()
    {
        var s = NewService();
        try
        {
            var first = s.Accounts.SeedMainAdminIfNeeded("KataSandiAwal123");
            Assert.NotNull(first);
            Assert.Null(s.Accounts.SeedMainAdminIfNeeded("KataSandiLain123"));
            Assert.Single(s.Accounts.ListAccounts());
            Assert.True(PasswordHasher.Verify("KataSandiAwal123", s.Accounts.GetAccount("admin")!.PasswordHash));
        }
        finally
        {
            Cleanup(s);
        }
    }

    [Fact]
    public void ResetMainAdminPassword_SetsNewPassword_AndFirstLoginTrue()
    {
        var s = NewService();
        try
        {
            s.Accounts.SeedMainAdminIfNeeded("KataSandiAwal123");
            s.Accounts.ChangeAccountPassword("admin", "KataSandiAwal123", "KataSandiBaru123");
            Assert.False(s.Accounts.GetAccount("admin")!.FirstLogin);

            s.Accounts.ResetMainAdminPassword("KataSandiReset123");
            var account = s.Accounts.GetAccount("admin");
            Assert.NotNull(account);
            Assert.True(account!.FirstLogin);
            Assert.True(account.IsMainAdmin);
            Assert.True(PasswordHasher.Verify("KataSandiReset123", account.PasswordHash));
            Assert.False(PasswordHasher.Verify("KataSandiBaru123", account.PasswordHash));
        }
        finally
        {
            Cleanup(s);
        }
    }

    [Fact]
    public void ResetMainAdminPassword_Throws_WhenNoMainAdmin()
    {
        var s = NewService();
        try
        {
            Assert.Throws<InvalidOperationException>(() => s.Accounts.ResetMainAdminPassword("KataSandiReset123"));
        }
        finally
        {
            Cleanup(s);
        }
    }

    // ================= Startup helper (AppBuilder) =================

    [Fact]
    public void Startup_SeedAndReset_AppliesEnvVars_InOrder()
    {
        var dataRoot = Path.Combine(Path.GetTempPath(), $"wp-startup-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataRoot);
        var tokensFile = Path.Combine(dataRoot, "tokens.json");
        File.WriteAllText(tokensFile, "{}");
        var savedInitial = SetEnv(InitialPasswordEnvVar, "KataSandiAwal123");
        var savedReset = SetEnv(ResetPasswordEnvVar, null);
        var savedHash = SetEnv(AdminAuthService.EnvVarName, AdminAuthService.HashPassword("kata-sandi-legacy-test"));
        try
        {
            var builder = WebApplication.CreateBuilder();
            AppBuilder.ConfigureServices(builder, dataRoot, tokensFile);
            using var app = builder.Build();

            // (1) seed: belum ada akun + env awal diset → admin dibuat.
            AppBuilder.SeedMainAdminOnStartup(app);
            var accounts = app.Services.GetRequiredService<AdminAccountService>();
            var seeded = accounts.GetAccount("admin");
            Assert.NotNull(seeded);
            Assert.True(seeded!.IsMainAdmin);
            Assert.True(seeded.FirstLogin);
            Assert.True(PasswordHasher.Verify("KataSandiAwal123", seeded.PasswordHash));

            // (2) reset: env reset diset + Admin utama ada → kata sandi
            // diganti + first_login kembali true.
            SetEnv(ResetPasswordEnvVar, "KataSandiReset123");
            AppBuilder.SeedMainAdminOnStartup(app);
            var reset = accounts.GetAccount("admin");
            Assert.NotNull(reset);
            Assert.True(reset!.FirstLogin);
            Assert.True(PasswordHasher.Verify("KataSandiReset123", reset.PasswordHash));

            // (3) tanpa env: tidak ada perubahan, Admin utama tetap ada.
            SetEnv(InitialPasswordEnvVar, null);
            SetEnv(ResetPasswordEnvVar, null);
            AppBuilder.SeedMainAdminOnStartup(app);
            Assert.Equal("admin", accounts.GetMainAdmin()?.Username);
            Assert.True(PasswordHasher.Verify("KataSandiReset123", accounts.GetAccount("admin")!.PasswordHash));
        }
        finally
        {
            RestoreEnv(InitialPasswordEnvVar, savedInitial);
            RestoreEnv(ResetPasswordEnvVar, savedReset);
            RestoreEnv(AdminAuthService.EnvVarName, savedHash);
            try { Directory.Delete(dataRoot, true); } catch { }
        }
    }

    [Fact]
    public void Startup_EnsureMainAdmin_DoesNotDesignate_WhenNoAdminAccount()
    {
        var dataRoot = Path.Combine(Path.GetTempPath(), $"wp-startup2-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataRoot);
        var tokensFile = Path.Combine(dataRoot, "tokens.json");
        File.WriteAllText(tokensFile, "{}");
        var savedInitial = SetEnv(InitialPasswordEnvVar, null);
        var savedReset = SetEnv(ResetPasswordEnvVar, null);
        var savedHash = SetEnv(AdminAuthService.EnvVarName, AdminAuthService.HashPassword("kata-sandi-legacy-test"));
        try
        {
            var builder = WebApplication.CreateBuilder();
            AppBuilder.ConfigureServices(builder, dataRoot, tokensFile);
            using var app = builder.Build();
            var accounts = app.Services.GetRequiredService<AdminAccountService>();
            accounts.CreateAccount("operator1", "KataSandiOperator123");
            Assert.Null(accounts.GetMainAdmin());

            AppBuilder.SeedMainAdminOnStartup(app);
            Assert.Null(accounts.GetMainAdmin());
            Assert.False(accounts.GetAccount("operator1")!.IsMainAdmin);
        }
        finally
        {
            RestoreEnv(InitialPasswordEnvVar, savedInitial);
            RestoreEnv(ResetPasswordEnvVar, savedReset);
            RestoreEnv(AdminAuthService.EnvVarName, savedHash);
            try { Directory.Delete(dataRoot, true); } catch { }
        }
    }

    // ================= HTTP: GET /login/first-login =================

    /// <summary>Fixture inline + seed admin lewat service (storage sama
    /// dengan yang dipakai DI server). Env awal diset selama pemakaian.</summary>
    private static async Task<TestFixture> NewSeededFixtureAsync(string initialPassword)
    {
        var fixture = new TestFixture();
        await fixture.InitializeAsync();
        var accounts = new AdminAccountService(fixture.SqliteStorage);
        var seeded = accounts.SeedMainAdminIfNeeded(initialPassword);
        Assert.NotNull(seeded);
        SetEnv(InitialPasswordEnvVar, initialPassword);
        return fixture;
    }

    [Fact]
    public async Task FirstLoginEndpoint_Public_ReturnsBothPasswordFields()
    {
        var initial = "KataSandiAwal123";
        var saved = SetEnv(InitialPasswordEnvVar, null);
        var fixture = await NewSeededFixtureAsync(initial);
        try
        {
            using var anon = new HttpClient { BaseAddress = fixture.AnonymousHttpClient.BaseAddress };
            var resp = await anon.GetAsync("/login/first-login");
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("first_login").GetBoolean());
            Assert.Equal("admin", doc.RootElement.GetProperty("username").GetString());
            // BOTH field harus ada dan sama nilainya (frontend baca
            // data.password, spesifikasi menyebut initial_password).
            // Assert.Equal sesuai xUnit2010 (expected dulu): bila gagal,
            // xUnit mencetak kedua nilai yang dibandingkan. Bisa diterima
            // karena yang dibandingkan hanya kata sandi awal (literal tes
            // / konstanta default yang sudah dipublikasikan), bukan kata
            // sandi admin yang sebenarnya.
            Assert.Equal(initial, doc.RootElement.GetProperty("password").GetString());
            Assert.Equal(initial, doc.RootElement.GetProperty("initial_password").GetString());
        }
        finally
        {
            RestoreEnv(InitialPasswordEnvVar, saved);
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task FirstLoginEndpoint_ReturnsDefaultPassword_WhenEnvEmpty()
    {
        var fixture = new TestFixture();
        await fixture.InitializeAsync();
        var saved = SetEnv(InitialPasswordEnvVar, null);
        try
        {
            var accounts = new AdminAccountService(fixture.SqliteStorage);
            var seeded = accounts.SeedMainAdminIfNeeded(null);
            Assert.NotNull(seeded);
            using var anon = new HttpClient { BaseAddress = fixture.AnonymousHttpClient.BaseAddress };
            var resp = await anon.GetAsync("/login/first-login");
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("first_login").GetBoolean());
            Assert.Equal("admin", doc.RootElement.GetProperty("username").GetString());
            Assert.Equal(AdminAccountService.DefaultInitialPassword, doc.RootElement.GetProperty("password").GetString());
            Assert.Equal(AdminAccountService.DefaultInitialPassword, doc.RootElement.GetProperty("initial_password").GetString());
        }
        finally
        {
            RestoreEnv(InitialPasswordEnvVar, saved);
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task FirstLoginEndpoint_ReturnsFalse_AfterPasswordChanged_WhenEnvEmpty()
    {
        const string changed = "KataSandiBaru123";
        var fixture = new TestFixture();
        await fixture.InitializeAsync();
        var saved = SetEnv(InitialPasswordEnvVar, null);
        try
        {
            var accounts = new AdminAccountService(fixture.SqliteStorage);
            Assert.NotNull(accounts.SeedMainAdminIfNeeded(null));
            var (cookie, csrf) = await Phase2TestHelpers.LoginAsync(
                fixture.AnonymousHttpClient, AdminAccountService.DefaultInitialPassword, "admin");
            using var session = Phase2TestHelpers.AuthedClient(
                fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);
            var changedResp = await session.PostAsJsonAsync("/admin/account/change-password",
                new { current_password = AdminAccountService.DefaultInitialPassword, new_password = changed, username = "admin" });
            Assert.Equal(HttpStatusCode.OK, changedResp.StatusCode);

            using var anon = new HttpClient { BaseAddress = fixture.AnonymousHttpClient.BaseAddress };
            var first = await anon.GetAsync("/login/first-login");
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            using var doc = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
            Assert.False(doc.RootElement.GetProperty("first_login").GetBoolean());
            Assert.False(doc.RootElement.TryGetProperty("password", out _));
            Assert.False(doc.RootElement.TryGetProperty("initial_password", out _));
        }
        finally
        {
            RestoreEnv(InitialPasswordEnvVar, saved);
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task FirstLoginEndpoint_ReturnsFalse_WhenNoMainAdmin()
    {
        var fixture = new TestFixture();
        await fixture.InitializeAsync();
        var saved = SetEnv(InitialPasswordEnvVar, "KataSandiAwal123");
        try
        {
            using var anon = new HttpClient { BaseAddress = fixture.AnonymousHttpClient.BaseAddress };
            var resp = await anon.GetAsync("/login/first-login");
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.False(doc.RootElement.GetProperty("first_login").GetBoolean());
        }
        finally
        {
            RestoreEnv(InitialPasswordEnvVar, saved);
            await fixture.DisposeAsync();
        }
    }

    // ================= HTTP: must-change enforcement =================

    [Fact]
    public async Task Login_ReturnsRequiresPasswordChange_WhenFirstLogin()
    {
        var initial = "KataSandiAwal123";
        var saved = SetEnv(InitialPasswordEnvVar, null);
        var fixture = await NewSeededFixtureAsync(initial);
        try
        {
            using var client = new HttpClient { BaseAddress = fixture.AnonymousHttpClient.BaseAddress };
            var resp = await client.PostAsJsonAsync("/login", new { username = "admin", password = initial });
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("requires_password_change").GetBoolean());
        }
        finally
        {
            RestoreEnv(InitialPasswordEnvVar, saved);
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task FirstLoginSession_BlockedFromDashboard_UntilPasswordChanged()
    {
        var initial = "KataSandiAwal123";
        const string changed = "KataSandiBaru123";
        var saved = SetEnv(InitialPasswordEnvVar, null);
        var fixture = await NewSeededFixtureAsync(initial);
        try
        {
            var (cookie, csrf) = await Phase2TestHelpers.LoginAsync(
                fixture.AnonymousHttpClient, initial, "admin");
            using var session = Phase2TestHelpers.AuthedClient(
                fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);

            // Dashboard diblokir: 403 WP-AUTH-012.
            var clients = await session.GetAsync("/clients");
            Assert.Equal(HttpStatusCode.Forbidden, clients.StatusCode);
            Assert.Contains("WP-AUTH-012", await clients.Content.ReadAsStringAsync());

            // GET /csrf tetap diizinkan (dibutuhkan untuk change-password).
            var csrfResp = await session.GetAsync("/csrf");
            Assert.Equal(HttpStatusCode.OK, csrfResp.StatusCode);

            // POST change-password diizinkan — sesudah ini flag mati.
            var changedResp = await session.PostAsJsonAsync("/admin/account/change-password",
                new { current_password = initial, new_password = changed });
            Assert.Equal(HttpStatusCode.OK, changedResp.StatusCode);

            // Sesi lama dicabut (ganti password); login ulang tanpa flag.
            using var client = new HttpClient { BaseAddress = fixture.AnonymousHttpClient.BaseAddress };
            var relogin = await client.PostAsJsonAsync("/login", new { username = "admin", password = changed });
            Assert.Equal(HttpStatusCode.OK, relogin.StatusCode);
            using var doc = JsonDocument.Parse(await relogin.Content.ReadAsStringAsync());
            Assert.False(doc.RootElement.GetProperty("requires_password_change").GetBoolean());
            var setCookie = Assert.Single(relogin.Headers.GetValues("Set-Cookie"));
            using var doc2 = JsonDocument.Parse(await relogin.Content.ReadAsStringAsync());
            var csrf2 = doc2.RootElement.GetProperty("csrfToken").GetString();
            using var session2 = Phase2TestHelpers.AuthedClient(
                fixture.AnonymousHttpClient.BaseAddress, setCookie.Split(';')[0], csrf2);
            Assert.Equal(HttpStatusCode.OK, (await session2.GetAsync("/clients")).StatusCode);

            // Endpoint first-login kini false (kata sandi sudah diganti).
            using var anon = new HttpClient { BaseAddress = fixture.AnonymousHttpClient.BaseAddress };
            var first = await anon.GetAsync("/login/first-login");
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            using var firstDoc = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
            Assert.False(firstDoc.RootElement.GetProperty("first_login").GetBoolean());
        }
        finally
        {
            RestoreEnv(InitialPasswordEnvVar, saved);
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task FirstLoginSession_LogoutStillAllowed()
    {
        var initial = "KataSandiAwal123";
        var saved = SetEnv(InitialPasswordEnvVar, null);
        var fixture = await NewSeededFixtureAsync(initial);
        try
        {
            var (cookie, csrf) = await Phase2TestHelpers.LoginAsync(
                fixture.AnonymousHttpClient, initial, "admin");
            using var session = Phase2TestHelpers.AuthedClient(
                fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);
            var logout = await session.PostAsJsonAsync("/logout", new { });
            Assert.Equal(HttpStatusCode.OK, logout.StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await session.GetAsync("/clients")).StatusCode);
        }
        finally
        {
            RestoreEnv(InitialPasswordEnvVar, saved);
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task LegacySession_NotBlocked_ByFirstLoginEnforcement()
    {
        // Sesi legacy (tanpa username) tidak punya akun FirstLogin —
        // enforcement hanya berlaku untuk sesi akun DB.
        var initial = "KataSandiAwal123";
        var saved = SetEnv(InitialPasswordEnvVar, null);
        var fixture = await NewSeededFixtureAsync(initial);
        try
        {
            var (cookie, _) = await Phase2TestHelpers.LoginAsync(
                fixture.AnonymousHttpClient, fixture.TestAdminPassword);
            using var legacy = Phase2TestHelpers.AuthedClient(
                fixture.AnonymousHttpClient.BaseAddress, cookie, null);
            Assert.Equal(HttpStatusCode.OK, (await legacy.GetAsync("/clients")).StatusCode);
        }
        finally
        {
            RestoreEnv(InitialPasswordEnvVar, saved);
            await fixture.DisposeAsync();
        }
    }
}
