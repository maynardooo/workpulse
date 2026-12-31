using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using WorkPulse.Server.Auth;
using Xunit;

namespace WorkPulse.Server.Tests;

/// <summary>
/// Tes Fase 2.3 + 2.9 — hash ber-salt (M-S4) + manajemen akun admin di
/// dashboard (WP-AUTH-011):
/// - hash baru PBKDF2 ber-salt; kata sandi lama ditolak SETELAH diganti,
///   kata sandi baru diterima; hash env lama tetap bisa login SAMPAI diganti.
/// - admin bisa ganti password + buat akun baru tanpa edit compose.
/// - endpoint tanpa sesi/CSRF ditolak.
/// Class TERPISAH dengan fixture sendiri. Tes migrasi (yang mematikan
/// login legacy) memakai fixture INLINE sendiri supaya tidak merusak
/// tes lain di class ini.
/// </summary>
public class AdminAccountTests : IClassFixture<TestFixture>
{
    private readonly TestFixture _fixture;

    public AdminAccountTests(TestFixture fixture)
    {
        _fixture = fixture;
    }

    private static string UniqueUsername(string prefix) => $"{prefix}-{Guid.NewGuid():N}".Substring(0, 24);

    [Fact]
    public void PasswordHasher_IsSalted_Verifies_AndDiffersPerHash()
    {
        var hash1 = PasswordHasher.Hash("KataSandiYangSama123");
        var hash2 = PasswordHasher.Hash("KataSandiYangSama123");

        // Format ber-salt: pbkdf2:iterasi:garam:hash — bukan SHA-256 hex.
        Assert.StartsWith("pbkdf2:600000:", hash1);
        Assert.True(PasswordHasher.IsSaltedHashFormat(hash1));
        Assert.False(PasswordHasher.IsSaltedHashFormat(AdminAuthService.HashPassword("x")));

        // Salt acak: kata sandi sama → hash berbeda.
        Assert.NotEqual(hash1, hash2);

        Assert.True(PasswordHasher.Verify("KataSandiYangSama123", hash1));
        Assert.True(PasswordHasher.Verify("KataSandiYangSama123", hash2));
        Assert.False(PasswordHasher.Verify("kata-sandi-salah", hash1));
        Assert.False(PasswordHasher.Verify("KataSandiYangSama123", "bukan-format-hash"));
        Assert.False(PasswordHasher.Verify("", hash1));
    }

    [Fact]
    public async Task LegacyLogin_WithoutUsername_StillWorks()
    {
        // login.html lama hanya mengirim password — jalur legacy tetap hidup
        // selama belum ada migrasi (fixture class ini tidak pernah migrasi).
        using var client = new HttpClient { BaseAddress = _fixture.AnonymousHttpClient.BaseAddress };
        var resp = await client.PostAsJsonAsync("/login", new { password = _fixture.TestAdminPassword });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        // Sesi legacy tidak membawa nama akun.
        Assert.True(doc.RootElement.TryGetProperty("username", out var username)
            && username.ValueKind == JsonValueKind.Null);
    }

    [Fact]
    public async Task CreateAccount_ThenLoginAsNewAccount()
    {
        var username = UniqueUsername("operator");
        const string password = "KataSandiOperator123";

        var (cookie, csrf) = await Phase2TestHelpers.LoginAsync(
            _fixture.AnonymousHttpClient, _fixture.TestAdminPassword);
        using var admin = Phase2TestHelpers.AuthedClient(
            _fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);

        var created = await admin.PostAsJsonAsync("/admin/accounts",
            new { username, password });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using (var doc = JsonDocument.Parse(await created.Content.ReadAsStringAsync()))
        {
            Assert.Equal(username, doc.RootElement.GetProperty("username").GetString());
        }

        // Akun baru bisa login (dengan username) dan membuka /clients.
        var (cookie2, _) = await Phase2TestHelpers.LoginAsync(
            _fixture.AnonymousHttpClient, password, username);
        using var asNew = Phase2TestHelpers.AuthedClient(
            _fixture.AnonymousHttpClient.BaseAddress, cookie2, csrfToken: null);
        var clients = await asNew.GetAsync("/clients");
        Assert.Equal(HttpStatusCode.OK, clients.StatusCode);

        // Daftar akun memuat akun baru — tanpa hash apa pun di respons.
        var list = await admin.GetAsync("/admin/accounts");
        var listBody = await list.Content.ReadAsStringAsync();
        Assert.Contains(username, listBody);
        Assert.DoesNotContain("password_hash", listBody);
        Assert.DoesNotContain("pbkdf2:", listBody);
    }

    [Fact]
    public async Task CreateAccount_Duplicate_Returns409()
    {
        var username = UniqueUsername("ganda");
        var (cookie, csrf) = await Phase2TestHelpers.LoginAsync(
            _fixture.AnonymousHttpClient, _fixture.TestAdminPassword);
        using var admin = Phase2TestHelpers.AuthedClient(
            _fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);

        var first = await admin.PostAsJsonAsync("/admin/accounts",
            new { username, password = "KataSandiGanda123" });
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);

        var second = await admin.PostAsJsonAsync("/admin/accounts",
            new { username, password = "KataSandiLain123" });
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Contains("WP-AUTH-011", await second.Content.ReadAsStringAsync());
    }

    // ================= Rename akun admin =================

    [Fact]
    public async Task RenameAccount_Success_OldLoginFails_NewLoginWorks()
    {
        var oldUsername = UniqueUsername("lama");
        var newUsername = UniqueUsername("baru");
        const string password = "KataSandiRename123";

        var (cookie, csrf) = await Phase2TestHelpers.LoginAsync(
            _fixture.AnonymousHttpClient, _fixture.TestAdminPassword);
        using var admin = Phase2TestHelpers.AuthedClient(
            _fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);
        var created = await admin.PostAsJsonAsync("/admin/accounts",
            new { username = oldUsername, password });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        var (selfCookie, selfCsrf) = await Phase2TestHelpers.LoginAsync(
            _fixture.AnonymousHttpClient, password, oldUsername);
        using var asSelf = Phase2TestHelpers.AuthedClient(
            _fixture.AnonymousHttpClient.BaseAddress, selfCookie, selfCsrf);
        var renamed = await asSelf.PostAsJsonAsync("/admin/accounts/rename",
            new { username = oldUsername, new_username = newUsername });
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        using (var doc = JsonDocument.Parse(await renamed.Content.ReadAsStringAsync()))
        {
            Assert.Equal(newUsername, doc.RootElement.GetProperty("username").GetString());
            Assert.Equal(oldUsername, doc.RootElement.GetProperty("old_username").GetString());
        }

        // Daftar akun memuat nama baru, bukan nama lama.
        var listResp = await admin.GetAsync("/admin/accounts");
        Assert.Equal(HttpStatusCode.OK, listResp.StatusCode);
        var listBody = await listResp.Content.ReadAsStringAsync();
        Assert.Contains(newUsername, listBody);
        Assert.DoesNotContain(oldUsername, listBody);

        // Login nama lama ditolak, nama baru diterima dengan kata sandi sama.
        using var badClient = new HttpClient { BaseAddress = _fixture.AnonymousHttpClient.BaseAddress };
        var badLogin = await badClient.PostAsJsonAsync("/login",
            new { username = oldUsername, password });
        Assert.Equal(HttpStatusCode.Unauthorized, badLogin.StatusCode);

        var (cookie2, _) = await Phase2TestHelpers.LoginAsync(
            _fixture.AnonymousHttpClient, password, newUsername);
        using var asRenamed = Phase2TestHelpers.AuthedClient(
            _fixture.AnonymousHttpClient.BaseAddress, cookie2, csrfToken: null);
        Assert.Equal(HttpStatusCode.OK, (await asRenamed.GetAsync("/clients")).StatusCode);
    }

    [Fact]
    public async Task RenameAccount_LegacySession_Returns403()
    {
        var (cookie, csrf) = await Phase2TestHelpers.LoginAsync(
            _fixture.AnonymousHttpClient, _fixture.TestAdminPassword);
        using var admin = Phase2TestHelpers.AuthedClient(
            _fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);
        var resp = await admin.PostAsJsonAsync("/admin/accounts/rename",
            new { username = "tidak-ada-xyz", new_username = UniqueUsername("baru") });
        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        Assert.Contains("WP-AUTH-011", await resp.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task RenameAccount_Duplicate_Returns409()
    {
        var first = UniqueUsername("satu");
        var second = UniqueUsername("dua");
        var (cookie, csrf) = await Phase2TestHelpers.LoginAsync(
            _fixture.AnonymousHttpClient, _fixture.TestAdminPassword);
        using var admin = Phase2TestHelpers.AuthedClient(
            _fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);
        var created1 = await admin.PostAsJsonAsync("/admin/accounts",
            new { username = first, password = "KataSandiSatu123" });
        Assert.Equal(HttpStatusCode.Created, created1.StatusCode);
        var created2 = await admin.PostAsJsonAsync("/admin/accounts",
            new { username = second, password = "KataSandiDua123" });
        Assert.Equal(HttpStatusCode.Created, created2.StatusCode);

        var (firstCookie, firstCsrf) = await Phase2TestHelpers.LoginAsync(
            _fixture.AnonymousHttpClient, "KataSandiSatu123", first);
        using var asFirst = Phase2TestHelpers.AuthedClient(
            _fixture.AnonymousHttpClient.BaseAddress, firstCookie, firstCsrf);
        var resp = await asFirst.PostAsJsonAsync("/admin/accounts/rename",
            new { username = first, new_username = second });
        Assert.Equal(HttpStatusCode.Conflict, resp.StatusCode);
        Assert.Contains("WP-AUTH-011", await resp.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task RenameAccount_InvalidName_Returns400()
    {
        var username = UniqueUsername("valid");
        var (cookie, csrf) = await Phase2TestHelpers.LoginAsync(
            _fixture.AnonymousHttpClient, _fixture.TestAdminPassword);
        using var admin = Phase2TestHelpers.AuthedClient(
            _fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);
        var created = await admin.PostAsJsonAsync("/admin/accounts",
            new { username, password = "KataSandiValid123" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        var (selfCookie, selfCsrf) = await Phase2TestHelpers.LoginAsync(
            _fixture.AnonymousHttpClient, "KataSandiValid123", username);
        using var asSelf = Phase2TestHelpers.AuthedClient(
            _fixture.AnonymousHttpClient.BaseAddress, selfCookie, selfCsrf);
        var resp = await asSelf.PostAsJsonAsync("/admin/accounts/rename",
            new { username, new_username = "ab" });
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.Contains("WP-AUTH-011", await resp.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task RenameAccount_SelfRename_RevokesOwnSession()
    {
        var username = UniqueUsername("diri");
        var newUsername = UniqueUsername("diri-baru");
        const string password = "KataSandiDiri123";

        var (cookie, csrf) = await Phase2TestHelpers.LoginAsync(
            _fixture.AnonymousHttpClient, _fixture.TestAdminPassword);
        using var admin = Phase2TestHelpers.AuthedClient(
            _fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);
        var created = await admin.PostAsJsonAsync("/admin/accounts",
            new { username, password });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        var (cookie2, csrf2) = await Phase2TestHelpers.LoginAsync(
            _fixture.AnonymousHttpClient, password, username);
        using var asUser = Phase2TestHelpers.AuthedClient(
            _fixture.AnonymousHttpClient.BaseAddress, cookie2, csrf2);
        var renamed = await asUser.PostAsJsonAsync("/admin/accounts/rename",
            new { username, new_username = newUsername });
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        using (var doc = JsonDocument.Parse(await renamed.Content.ReadAsStringAsync()))
        {
            Assert.True(doc.RootElement.GetProperty("requires_relogin").GetBoolean());
        }

        // Sesi lama (nama lama) sudah dicabut.
        var stale = await asUser.GetAsync("/clients");
        Assert.Equal(HttpStatusCode.Unauthorized, stale.StatusCode);

        // Login ulang dengan nama baru + kata sandi sama berhasil.
        var (cookie3, _) = await Phase2TestHelpers.LoginAsync(
            _fixture.AnonymousHttpClient, password, newUsername);
        using var asRenamed = Phase2TestHelpers.AuthedClient(
            _fixture.AnonymousHttpClient.BaseAddress, cookie3, csrfToken: null);
        Assert.Equal(HttpStatusCode.OK, (await asRenamed.GetAsync("/clients")).StatusCode);
    }

    [Fact]
    public async Task RenameAccount_MainAdmin_KeepsMainAdminFlag()
    {
        // Fixture INLINE: seed Admin utama langsung di storage supaya tidak
        // mengganggu fixture class lain.
        var fixture = new TestFixture();
        await fixture.InitializeAsync();
        try
        {
            const string password = "KataSandiKepala123";
            var now = DateTimeOffset.UtcNow;
            fixture.SqliteStorage.UpsertAdminAccount(new AdminAccount(
                "kepala1", PasswordHasher.Hash(password), now, now, IsMainAdmin: true));

            var (cookie, csrf) = await Phase2TestHelpers.LoginAsync(
                fixture.AnonymousHttpClient, password, "kepala1");
            using var admin = Phase2TestHelpers.AuthedClient(
                fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);
            var renamed = await admin.PostAsJsonAsync("/admin/accounts/rename",
                new { username = "kepala1", new_username = "kepala2" });
            Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);

            // Sesi sendiri dicabut (rename diri) — login ulang dengan nama baru.
            var (cookie2, _) = await Phase2TestHelpers.LoginAsync(
                fixture.AnonymousHttpClient, password, "kepala2");
            using var asRenamed = Phase2TestHelpers.AuthedClient(
                fixture.AnonymousHttpClient.BaseAddress, cookie2, csrfToken: null);
            var list = await asRenamed.GetAsync("/admin/accounts");
            Assert.Equal(HttpStatusCode.OK, list.StatusCode);
            using var doc = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
            var accounts = doc.RootElement.GetProperty("accounts");
            var renamedEntry = accounts.EnumerateArray()
                .First(e => e.GetProperty("username").GetString() == "kepala2");
            Assert.True(renamedEntry.GetProperty("is_main_admin").GetBoolean());
            Assert.DoesNotContain(accounts.EnumerateArray(),
                e => e.GetProperty("username").GetString() == "kepala1");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    // ================= Reset kata sandi hanya Admin utama =================

    private static async Task<(TestFixture Fixture, string Main, string Other)> NewResetFixtureAsync()
    {
        var fixture = new TestFixture();
        await fixture.InitializeAsync();
        var now = DateTimeOffset.UtcNow;
        fixture.SqliteStorage.UpsertAdminAccount(new AdminAccount(
            "kepala1", PasswordHasher.Hash("KataSandiKepala123"), now, now, IsMainAdmin: true));
        fixture.SqliteStorage.UpsertAdminAccount(new AdminAccount(
            "operator1", PasswordHasher.Hash("KataSandiOperator123"), now, now));
        fixture.SqliteStorage.UpsertAdminAccount(new AdminAccount(
            "operator2", PasswordHasher.Hash("KataSandiOperator123"), now, now));
        return (fixture, "kepala1", "operator1");
    }

    [Fact]
    public async Task ResetPassword_ByMainAdmin_Succeeds()
    {
        var (fixture, main, other) = await NewResetFixtureAsync();
        try
        {
            var (cookie, csrf) = await Phase2TestHelpers.LoginAsync(
                fixture.AnonymousHttpClient, "KataSandiKepala123", main);
            using var asMain = Phase2TestHelpers.AuthedClient(
                fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);
            var reset = await asMain.PostAsJsonAsync("/admin/accounts/reset-password",
                new { username = other, new_password = "KataSandiBaru123" });
            Assert.Equal(HttpStatusCode.OK, reset.StatusCode);

            // Kata sandi lama ditolak, baru diterima.
            using var badClient = new HttpClient { BaseAddress = fixture.AnonymousHttpClient.BaseAddress };
            Assert.Equal(HttpStatusCode.Unauthorized,
                (await badClient.PostAsJsonAsync("/login", new { username = other, password = "KataSandiOperator123" })).StatusCode);
            var (cookie2, _) = await Phase2TestHelpers.LoginAsync(
                fixture.AnonymousHttpClient, "KataSandiBaru123", other);
            using var asUser = Phase2TestHelpers.AuthedClient(
                fixture.AnonymousHttpClient.BaseAddress, cookie2, csrfToken: null);
            Assert.Equal(HttpStatusCode.OK, (await asUser.GetAsync("/clients")).StatusCode);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task ResetPassword_ByRegularAdmin_Returns403_AndPasswordUnchanged()
    {
        var (fixture, _, _) = await NewResetFixtureAsync();
        try
        {
            var (cookie, csrf) = await Phase2TestHelpers.LoginAsync(
                fixture.AnonymousHttpClient, "KataSandiOperator123", "operator1");
            using var asRegular = Phase2TestHelpers.AuthedClient(
                fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);
            var reset = await asRegular.PostAsJsonAsync("/admin/accounts/reset-password",
                new { username = "operator2", new_password = "KataSandiBaru123" });
            Assert.Equal(HttpStatusCode.Forbidden, reset.StatusCode);
            Assert.Contains("WP-AUTH-011", await reset.Content.ReadAsStringAsync());

            // Kata sandi target tidak berubah.
            var (cookie2, _) = await Phase2TestHelpers.LoginAsync(
                fixture.AnonymousHttpClient, "KataSandiOperator123", "operator2");
            using var asTarget = Phase2TestHelpers.AuthedClient(
                fixture.AnonymousHttpClient.BaseAddress, cookie2, csrfToken: null);
            Assert.Equal(HttpStatusCode.OK, (await asTarget.GetAsync("/clients")).StatusCode);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task ResetPassword_MainAdminTarget_ByRegularAdmin_Returns403()
    {
        var (fixture, main, _) = await NewResetFixtureAsync();
        try
        {
            var (cookie, csrf) = await Phase2TestHelpers.LoginAsync(
                fixture.AnonymousHttpClient, "KataSandiOperator123", "operator1");
            using var asRegular = Phase2TestHelpers.AuthedClient(
                fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);
            var reset = await asRegular.PostAsJsonAsync("/admin/accounts/reset-password",
                new { username = main, new_password = "KataSandiBaru123" });
            Assert.Equal(HttpStatusCode.Forbidden, reset.StatusCode);
            Assert.Contains("WP-AUTH-011", await reset.Content.ReadAsStringAsync());

            // Kata sandi Admin utama tidak berubah.
            var (cookie2, _) = await Phase2TestHelpers.LoginAsync(
                fixture.AnonymousHttpClient, "KataSandiKepala123", main);
            using var asMain = Phase2TestHelpers.AuthedClient(
                fixture.AnonymousHttpClient.BaseAddress, cookie2, csrfToken: null);
            Assert.Equal(HttpStatusCode.OK, (await asMain.GetAsync("/clients")).StatusCode);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task ResetPassword_ByLegacySession_Returns403()
    {
        var (fixture, _, _) = await NewResetFixtureAsync();
        try
        {
            var (cookie, csrf) = await Phase2TestHelpers.LoginAsync(
                fixture.AnonymousHttpClient, fixture.TestAdminPassword);
            using var legacy = Phase2TestHelpers.AuthedClient(
                fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);
            var reset = await legacy.PostAsJsonAsync("/admin/accounts/reset-password",
                new { username = "operator1", new_password = "KataSandiBaru123" });
            Assert.Equal(HttpStatusCode.Forbidden, reset.StatusCode);
            Assert.Contains("WP-AUTH-011", await reset.Content.ReadAsStringAsync());
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task ChangePassword_Self_StillWorks_ForRegularAdmin()
    {
        // Penjaga: pembatasan reset tidak mengubah change-password —
        // admin biasa tetap bisa ganti kata sandi sendiri dengan
        // verifikasi kata sandi saat ini.
        var username = UniqueUsername("ganti-sendiri");
        const string oldPassword = "KataSandiLama123";
        const string newPassword = "KataSandiBaru123";

        var (cookie, csrf) = await Phase2TestHelpers.LoginAsync(
            _fixture.AnonymousHttpClient, _fixture.TestAdminPassword);
        using var admin = Phase2TestHelpers.AuthedClient(
            _fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);
        var created = await admin.PostAsJsonAsync("/admin/accounts",
            new { username, password = oldPassword });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        var (cookie2, csrf2) = await Phase2TestHelpers.LoginAsync(
            _fixture.AnonymousHttpClient, oldPassword, username);
        using var asUser = Phase2TestHelpers.AuthedClient(
            _fixture.AnonymousHttpClient.BaseAddress, cookie2, csrf2);
        var changed = await asUser.PostAsJsonAsync("/admin/account/change-password",
            new { current_password = oldPassword, new_password = newPassword });
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);

        var (cookie3, _) = await Phase2TestHelpers.LoginAsync(
            _fixture.AnonymousHttpClient, newPassword, username);
        using var asUserNew = Phase2TestHelpers.AuthedClient(
            _fixture.AnonymousHttpClient.BaseAddress, cookie3, csrfToken: null);
        Assert.Equal(HttpStatusCode.OK, (await asUserNew.GetAsync("/clients")).StatusCode);
    }

    [Fact]
    public async Task CreateAccount_ShortPassword_Returns400()
    {
        var (cookie, csrf) = await Phase2TestHelpers.LoginAsync(
            _fixture.AnonymousHttpClient, _fixture.TestAdminPassword);
        using var admin = Phase2TestHelpers.AuthedClient(
            _fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);
        var resp = await admin.PostAsJsonAsync("/admin/accounts",
            new { username = UniqueUsername("pendek"), password = "pendek" });
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.Contains("WP-AUTH-011", await resp.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task AccountAdmin_WithoutSession_Returns401()
    {
        // Client baru: jangan pakai AnonymousHttpClient fixture yang mungkin
        // menyimpan cookie login dari tes lain (lihat Phase2AuthTests).
        using var anon = new HttpClient { BaseAddress = _fixture.AnonymousHttpClient.BaseAddress };
        var resp = await anon.PostAsJsonAsync("/admin/accounts",
            new { username = "siapa", password = "KataSandi12345" });
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        var list = await anon.GetAsync("/admin/accounts");
        Assert.Equal(HttpStatusCode.Unauthorized, list.StatusCode);
    }

    [Fact]
    public async Task AccountAdmin_WithSession_WithoutCsrf_Returns403()
    {
        var (cookie, _) = await Phase2TestHelpers.LoginAsync(
            _fixture.AnonymousHttpClient, _fixture.TestAdminPassword);
        using var admin = Phase2TestHelpers.AuthedClient(
            _fixture.AnonymousHttpClient.BaseAddress, cookie, csrfToken: null);
        var resp = await admin.PostAsJsonAsync("/admin/accounts",
            new { username = UniqueUsername("nocsrf"), password = "KataSandi12345" });
        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
    }

    [Fact]
    public async Task ChangePassword_NamedAccount_OldRejected_NewAccepted()
    {
        var username = UniqueUsername("ganti");
        const string oldPassword = "KataSandiLama123";
        const string newPassword = "KataSandiBaru123";

        var (cookie, csrf) = await Phase2TestHelpers.LoginAsync(
            _fixture.AnonymousHttpClient, _fixture.TestAdminPassword);
        using var admin = Phase2TestHelpers.AuthedClient(
            _fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);
        var created = await admin.PostAsJsonAsync("/admin/accounts",
            new { username, password = oldPassword });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        var (cookie2, csrf2) = await Phase2TestHelpers.LoginAsync(
            _fixture.AnonymousHttpClient, oldPassword, username);
        using var asUser = Phase2TestHelpers.AuthedClient(
            _fixture.AnonymousHttpClient.BaseAddress, cookie2, csrf2);
        var changed = await asUser.PostAsJsonAsync("/admin/account/change-password",
            new { current_password = oldPassword, new_password = newPassword });
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        using (var doc = JsonDocument.Parse(await changed.Content.ReadAsStringAsync()))
        {
            Assert.True(doc.RootElement.GetProperty("requires_relogin").GetBoolean());
        }

        // Sesi lama (dipakai ganti password) sudah dicabut.
        var stale = await asUser.GetAsync("/clients");
        Assert.Equal(HttpStatusCode.Unauthorized, stale.StatusCode);

        // Kata sandi lama ditolak, kata sandi baru diterima.
        using var badClient = new HttpClient { BaseAddress = _fixture.AnonymousHttpClient.BaseAddress };
        var badLogin = await badClient.PostAsJsonAsync("/login",
            new { username, password = oldPassword });
        Assert.Equal(HttpStatusCode.Unauthorized, badLogin.StatusCode);

        var (cookie3, _) = await Phase2TestHelpers.LoginAsync(
            _fixture.AnonymousHttpClient, newPassword, username);
        using var asUserNew = Phase2TestHelpers.AuthedClient(
            _fixture.AnonymousHttpClient.BaseAddress, cookie3, csrfToken: null);
        Assert.Equal(HttpStatusCode.OK, (await asUserNew.GetAsync("/clients")).StatusCode);
    }

    [Fact]
    public async Task MigrateLegacyPassword_OldPasswordRejected_NewAccepted()
    {
        // Bukti akhir 2.3 — fixture INLINE: migrasi mematikan login legacy
        // untuk fixture ini saja.
        var fixture = new TestFixture();
        await fixture.InitializeAsync();
        try
        {
            var (cookie, csrf) = await Phase2TestHelpers.LoginAsync(
                fixture.AnonymousHttpClient, fixture.TestAdminPassword);
            using var admin = Phase2TestHelpers.AuthedClient(
                fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);

            // Hash lama (env) masih bisa login SEBELUM migrasi — dibuktikan
            // oleh login di atas yang berhasil.

            var changed = await admin.PostAsJsonAsync("/admin/account/change-password",
                new { current_password = fixture.TestAdminPassword, new_password = "KataSandiBaru456", username = "admin" });
            Assert.Equal(HttpStatusCode.OK, changed.StatusCode);

            // Sesi legacy lama dicabut.
            var stale = await admin.GetAsync("/clients");
            Assert.Equal(HttpStatusCode.Unauthorized, stale.StatusCode);

            // Kata sandi LAMA (env) ditolak SETELAH diganti — baik tanpa
            // username (jalur legacy) maupun sebagai akun "admin".
            using var legacyClient = new HttpClient { BaseAddress = fixture.AnonymousHttpClient.BaseAddress };
            var legacyLogin = await legacyClient.PostAsJsonAsync("/login",
                new { password = fixture.TestAdminPassword });
            Assert.Equal(HttpStatusCode.Unauthorized, legacyLogin.StatusCode);

            // Kata sandi BARU diterima (akun "admin", hash ber-salt).
            var (cookie2, _) = await Phase2TestHelpers.LoginAsync(
                fixture.AnonymousHttpClient, "KataSandiBaru456", "admin");
            using var asAdmin = Phase2TestHelpers.AuthedClient(
                fixture.AnonymousHttpClient.BaseAddress, cookie2, csrfToken: null);
            Assert.Equal(HttpStatusCode.OK, (await asAdmin.GetAsync("/clients")).StatusCode);

            // Hash baru di DB ber-salt (bukan SHA-256 hex lama).
            var account = fixture.SqliteStorage.GetAdminAccount("admin");
            Assert.NotNull(account);
            Assert.True(PasswordHasher.IsSaltedHashFormat(account!.PasswordHash));
            Assert.True(PasswordHasher.Verify("KataSandiBaru456", account.PasswordHash));
            Assert.False(PasswordHasher.Verify(fixture.TestAdminPassword, account.PasswordHash));
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task ChangePassword_WrongCurrent_DoesNotDisableLegacy()
    {
        // Kata sandi saat ini salah → 401, dan login legacy tetap hidup.
        var fixture = new TestFixture();
        await fixture.InitializeAsync();
        try
        {
            var (cookie, csrf) = await Phase2TestHelpers.LoginAsync(
                fixture.AnonymousHttpClient, fixture.TestAdminPassword);
            using var admin = Phase2TestHelpers.AuthedClient(
                fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);

            var changed = await admin.PostAsJsonAsync("/admin/account/change-password",
                new { current_password = "salah-salah", new_password = "KataSandiBaru789" });
            Assert.Equal(HttpStatusCode.Unauthorized, changed.StatusCode);

            // Legacy masih hidup: login ulang dengan kata sandi lama 200.
            using var legacyClient = new HttpClient { BaseAddress = fixture.AnonymousHttpClient.BaseAddress };
            var legacyLogin = await legacyClient.PostAsJsonAsync("/login",
                new { password = fixture.TestAdminPassword });
            Assert.Equal(HttpStatusCode.OK, legacyLogin.StatusCode);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task MigrateLegacyPassword_PasswordOnlyLogin_WithNewPassword_StillWorks()
    {
        // Tanpa-kunci-keluar (Settings): sesudah migrasi, login TANPA username
        // dengan kata sandi BARU tetap jalan — fallback ke akun DB "admin".
        // Kata sandi lama tetap ditolak (sudah dibuktikan tes migrasi di atas).
        var fixture = new TestFixture();
        await fixture.InitializeAsync();
        try
        {
            var (cookie, csrf) = await Phase2TestHelpers.LoginAsync(
                fixture.AnonymousHttpClient, fixture.TestAdminPassword);
            using var admin = Phase2TestHelpers.AuthedClient(
                fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);

            var changed = await admin.PostAsJsonAsync("/admin/account/change-password",
                new { current_password = fixture.TestAdminPassword, new_password = "KataSandiBaru456", username = "admin" });
            Assert.Equal(HttpStatusCode.OK, changed.StatusCode);

            // Login password-only dengan kata sandi BARU → 200, sesi "admin".
            using var client = new HttpClient { BaseAddress = fixture.AnonymousHttpClient.BaseAddress };
            var resp = await client.PostAsJsonAsync("/login", new { password = "KataSandiBaru456" });
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.Equal("admin", doc.RootElement.GetProperty("username").GetString());

            // Sesi itu bisa membuka /clients.
            var setCookie = Assert.Single(resp.Headers.GetValues("Set-Cookie"));
            using var asAdmin = Phase2TestHelpers.AuthedClient(
                fixture.AnonymousHttpClient.BaseAddress, setCookie.Split(';')[0], csrfToken: null);
            Assert.Equal(HttpStatusCode.OK, (await asAdmin.GetAsync("/clients")).StatusCode);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }
}
