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
/// Tes login pertama — dulu Tugas C (seed Admin utama + kata sandi awal),
/// kini seed dan kata sandi awal DIHAPUS: akun admin pertama dibuat lewat
/// POST /login/setup, dan GET /login/first-login hanya penanda needs_setup.
/// Yang tersisa di sini:
/// - reset kata sandi Admin utama via ADMIN_RESET_PASSWORD + startup,
/// - GET /login/first-login (needs_setup true/false, tanpa kredensial),
/// - requires_password_change di respons login + middleware memblokir
///   dashboard sesi first_login (403 WP-AUTH-012) kecuali change-password
///   / logout / csrf,
/// - change-password mematikan first_login permanen,
/// - sesi legacy tidak kena enforcement first-login.
/// Tes HTTP memakai fixture INLINE sendiri; env var diset/dikembalikan
/// di tiap tes (try/finally).
/// </summary>
public class FirstLoginTests
{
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

    // ================= Reset kata sandi Admin utama =================

    [Fact]
    public void ResetMainAdminPassword_SetsNewPassword_AndFirstLoginTrue()
    {
        var s = NewService();
        try
        {
            s.Accounts.CreateAccount("admin", "KataSandiAwal123");
            s.Accounts.SetMainAdmin("admin");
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
    public void Startup_ResetAndEnsureMainAdmin_AppliesEnvVars()
    {
        var dataRoot = Path.Combine(Path.GetTempPath(), $"wp-startup-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataRoot);
        var tokensFile = Path.Combine(dataRoot, "tokens.json");
        File.WriteAllText(tokensFile, "{}");
        var savedReset = SetEnv(ResetPasswordEnvVar, null);
        try
        {
            var builder = WebApplication.CreateBuilder();
            AppBuilder.ConfigureServices(builder, dataRoot, tokensFile);
            using var app = builder.Build();

            // (1) tanpa akun: startup TIDAK membuat akun apa pun.
            AppBuilder.EnsureMainAdminOnStartup(app);
            var accounts = app.Services.GetRequiredService<AdminAccountService>();
            Assert.Empty(accounts.ListAccounts());
            Assert.Null(accounts.GetMainAdmin());

            // (2) buat akun "admin" + tunjuk Main Admin, lalu reset via env.
            accounts.CreateAccount("admin", "KataSandiAwal123");
            accounts.SetMainAdmin("admin");
            SetEnv(ResetPasswordEnvVar, "KataSandiReset123");
            AppBuilder.EnsureMainAdminOnStartup(app);
            var reset = accounts.GetAccount("admin");
            Assert.NotNull(reset);
            Assert.True(reset!.FirstLogin);
            Assert.True(PasswordHasher.Verify("KataSandiReset123", reset.PasswordHash));

            // (3) tanpa env: tidak ada perubahan, Admin utama tetap ada.
            SetEnv(ResetPasswordEnvVar, null);
            AppBuilder.EnsureMainAdminOnStartup(app);
            Assert.Equal("admin", accounts.GetMainAdmin()?.Username);
            Assert.True(PasswordHasher.Verify("KataSandiReset123", accounts.GetAccount("admin")!.PasswordHash));
        }
        finally
        {
            RestoreEnv(ResetPasswordEnvVar, savedReset);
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
        var savedReset = SetEnv(ResetPasswordEnvVar, null);
        try
        {
            var builder = WebApplication.CreateBuilder();
            AppBuilder.ConfigureServices(builder, dataRoot, tokensFile);
            using var app = builder.Build();
            var accounts = app.Services.GetRequiredService<AdminAccountService>();
            accounts.CreateAccount("operator1", "KataSandiOperator123");
            Assert.Null(accounts.GetMainAdmin());

            AppBuilder.EnsureMainAdminOnStartup(app);
            Assert.Null(accounts.GetMainAdmin());
            Assert.False(accounts.GetAccount("operator1")!.IsMainAdmin);
        }
        finally
        {
            RestoreEnv(ResetPasswordEnvVar, savedReset);
            try { Directory.Delete(dataRoot, true); } catch { }
        }
    }

    // ================= HTTP: GET /login/first-login =================

    [Fact]
    public async Task FirstLoginEndpoint_ReturnsNeedsSetupTrue_WhenNoAccounts()
    {
        var fixture = new TestFixture();
        await fixture.InitializeAsync();
        try
        {
            new AdminAccountService(fixture.SqliteStorage).DisableLegacyLogin();
            using var anon = new HttpClient { BaseAddress = fixture.AnonymousHttpClient.BaseAddress };
            var resp = await anon.GetAsync("/login/first-login");
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("needs_setup").GetBoolean());
            // Tidak ada kredensial apa pun di respons (tidak ada kata
            // sandi awal lagi).
            Assert.False(doc.RootElement.TryGetProperty("password", out _));
            Assert.False(doc.RootElement.TryGetProperty("initial_password", out _));
            Assert.False(doc.RootElement.TryGetProperty("first_login", out _));
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task FirstLoginEndpoint_ReturnsNeedsSetupFalse_WhenAccountsExist()
    {
        var fixture = new TestFixture();
        await fixture.InitializeAsync();
        try
        {
            var accounts = new AdminAccountService(fixture.SqliteStorage);
            accounts.CreateAccount("operator1", "KataSandiOperator123");
            using var anon = new HttpClient { BaseAddress = fixture.AnonymousHttpClient.BaseAddress };
            var resp = await anon.GetAsync("/login/first-login");
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.False(doc.RootElement.GetProperty("needs_setup").GetBoolean());
            Assert.False(doc.RootElement.TryGetProperty("password", out _));
            Assert.False(doc.RootElement.TryGetProperty("initial_password", out _));
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    // ================= HTTP: must-change enforcement =================

    /// <summary>Fixture + akun "admin" (Admin utama) yang kata sandinya
    /// direset lewat ResetMainAdminPassword — FirstLogin=true, seperti
    /// keadaan sesudah reset kata sandi Admin utama.</summary>
    private static async Task<TestFixture> NewResetFixtureAsync(string resetPassword)
    {
        var fixture = new TestFixture();
        await fixture.InitializeAsync();
        var accounts = new AdminAccountService(fixture.SqliteStorage);
        accounts.CreateAccount("admin", "KataSandiAwal123");
        accounts.SetMainAdmin("admin");
        accounts.ResetMainAdminPassword(resetPassword);
        return fixture;
    }

    [Fact]
    public async Task Login_ReturnsRequiresPasswordChange_WhenFirstLogin()
    {
        const string reset = "KataSandiReset123";
        var fixture = await NewResetFixtureAsync(reset);
        try
        {
            using var client = new HttpClient { BaseAddress = fixture.AnonymousHttpClient.BaseAddress };
            var resp = await client.PostAsJsonAsync("/login", new { username = "admin", password = reset });
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("requires_password_change").GetBoolean());
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task FirstLoginSession_BlockedFromDashboard_UntilPasswordChanged()
    {
        const string reset = "KataSandiReset123";
        const string changed = "KataSandiBaru123";
        var fixture = await NewResetFixtureAsync(reset);
        try
        {
            var (cookie, csrf) = await Phase2TestHelpers.LoginAsync(
                fixture.AnonymousHttpClient, reset, "admin");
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
                new { current_password = reset, new_password = changed });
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

            // Endpoint first-login kini false (akun sudah ada).
            using var anon = new HttpClient { BaseAddress = fixture.AnonymousHttpClient.BaseAddress };
            var first = await anon.GetAsync("/login/first-login");
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            using var firstDoc = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
            Assert.False(firstDoc.RootElement.GetProperty("needs_setup").GetBoolean());
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task FirstLoginSession_LogoutStillAllowed()
    {
        const string reset = "KataSandiReset123";
        var fixture = await NewResetFixtureAsync(reset);
        try
        {
            var (cookie, csrf) = await Phase2TestHelpers.LoginAsync(
                fixture.AnonymousHttpClient, reset, "admin");
            using var session = Phase2TestHelpers.AuthedClient(
                fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);
            var logout = await session.PostAsJsonAsync("/logout", new { });
            Assert.Equal(HttpStatusCode.OK, logout.StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await session.GetAsync("/clients")).StatusCode);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task LegacySession_NotBlocked_ByFirstLoginEnforcement()
    {
        // Sesi legacy (tanpa username) tidak punya akun FirstLogin —
        // enforcement hanya berlaku untuk sesi akun DB.
        var fixture = new TestFixture();
        await fixture.InitializeAsync();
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
            await fixture.DisposeAsync();
        }
    }
}
