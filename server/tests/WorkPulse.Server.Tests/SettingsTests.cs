using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using WorkPulse.Server.Auth;
using WorkPulse.Server.Endpoints;
using WorkPulse.Server.Models;
using WorkPulse.Server.Storage;
using Xunit;

namespace WorkPulse.Server.Tests;

/// <summary>
/// Tes halaman Settings:
/// - aturan kategori tambah/ubah/hapus → tercatat di Catatan perubahan.
/// - akun buat → login → hapus; akun terakhir tidak bisa dihapus;
///   reset kata sandi akun lain.
/// - unduh CSV + cetak → tercatat di Catatan perubahan.
/// - meta retensi + /admin/me + perlindungan sesi.
/// Catatan perubahan dibaca lewat GET /admin/audit; tiap tes memakai pola/
/// nama unik (Guid) supaya tidak terganggu entri tes lain di fixture kelas.
/// </summary>
public class SettingsTests : IClassFixture<TestFixture>
{
    private readonly TestFixture _fixture;

    public SettingsTests(TestFixture fixture)
    {
        _fixture = fixture;
    }

    private static string UniqueDomain() => $"uji-{Guid.NewGuid():N}.com";

    private static string UniqueUsername(string prefix) => $"{prefix}-{Guid.NewGuid():N}".Substring(0, 24);

    private async Task<HttpClient> AdminClientAsync()
    {
        var (cookie, csrf) = await Phase2TestHelpers.LoginAsync(
            _fixture.AnonymousHttpClient, _fixture.TestAdminPassword);
        return Phase2TestHelpers.AuthedClient(
            _fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);
    }

    private static async Task<List<(string Actor, string Action)>> AuditEntriesAsync(HttpClient admin)
    {
        var resp = await admin.GetAsync("/admin/audit");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var result = new List<(string, string)>();
        foreach (var entry in doc.RootElement.GetProperty("entries").EnumerateArray())
        {
            result.Add((
                entry.GetProperty("actor").GetString()!,
                entry.GetProperty("action").GetString()!));
        }
        return result;
    }

    [Fact]
    public void AuditLog_AddAndList_RoundTrip()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"workpulse-audit-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        using var storage = new SqliteStorage(Path.Combine(dir, "workpulse.db"));

        storage.AddAuditEntry("admin", "mengubah youtube.com jadi Tidak produktif");
        storage.AddAuditEntry("operator-1", "mengunduh data CSV");

        var entries = storage.ListAuditEntries();
        Assert.Equal(2, entries.Count);
        // Terbaru dulu.
        Assert.Equal("operator-1", entries[0].Actor);
        Assert.Equal("mengunduh data CSV", entries[0].Action);
        Assert.Equal("admin", entries[1].Actor);
        Assert.Equal("mengubah youtube.com jadi Tidak produktif", entries[1].Action);
        Assert.True(entries[0].Id > entries[1].Id);
    }

    [Fact]
    public async Task Rules_AddChangeDelete_AreAudited()
    {
        var domain = UniqueDomain();
        using var admin = await AdminClientAsync();

        var added = await admin.PostAsJsonAsync("/rules",
            new { action = "upsert", kind = "domain", pattern = domain, category = "kerja" });
        Assert.Equal(HttpStatusCode.OK, added.StatusCode);

        var changed = await admin.PostAsJsonAsync("/rules",
            new { action = "upsert", kind = "domain", pattern = domain, category = "non-kerja" });
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);

        var deleted = await admin.PostAsJsonAsync("/rules",
            new { action = "delete", kind = "domain", pattern = domain });
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);

        var entries = await AuditEntriesAsync(admin);
        Assert.Contains(entries, e => e.Action == $"menambah aturan {domain} jadi Produktif");
        Assert.Contains(entries, e => e.Action == $"mengubah {domain} jadi Tidak produktif");
        Assert.Contains(entries, e => e.Action == $"menghapus aturan {domain}");
        // Aktornya sesi legacy fixture → "admin".
        Assert.Contains(entries, e => e.Actor == "admin" && e.Action == $"menghapus aturan {domain}");
    }

    [Fact]
    public async Task Account_CreateLoginDelete_Flow()
    {
        var username = UniqueUsername("hapus");
        const string password = "KataSandiHapus123";
        using var admin = await AdminClientAsync();

        var created = await admin.PostAsJsonAsync("/admin/accounts",
            new { username, password });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        // Akun baru bisa login.
        var (cookie2, _) = await Phase2TestHelpers.LoginAsync(
            _fixture.AnonymousHttpClient, password, username);
        using var asNew = Phase2TestHelpers.AuthedClient(
            _fixture.AnonymousHttpClient.BaseAddress, cookie2, csrfToken: null);
        Assert.Equal(HttpStatusCode.OK, (await asNew.GetAsync("/clients")).StatusCode);

        // Hapus akun (oleh admin fixture).
        var deleted = await admin.PostAsJsonAsync("/admin/accounts/delete",
            new { username });
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);

        // Akun yang dihapus tidak bisa login lagi.
        using var badClient = new HttpClient { BaseAddress = _fixture.AnonymousHttpClient.BaseAddress };
        var badLogin = await badClient.PostAsJsonAsync("/login",
            new { username, password });
        Assert.Equal(HttpStatusCode.Unauthorized, badLogin.StatusCode);

        var entries = await AuditEntriesAsync(admin);
        Assert.Contains(entries, e => e.Action == $"membuat akun {username}");
        Assert.Contains(entries, e => e.Action == $"menghapus akun {username}");
    }

    [Fact]
    public async Task Account_DeleteLast_Returns409()
    {
        // Fixture INLINE: sesudah migrasi hanya ada 1 akun DB ("admin").
        var fixture = new TestFixture();
        await fixture.InitializeAsync();
        try
        {
            var (cookie, csrf) = await Phase2TestHelpers.LoginAsync(
                fixture.AnonymousHttpClient, fixture.TestAdminPassword);
            using var legacyAdmin = Phase2TestHelpers.AuthedClient(
                fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);

            var changed = await legacyAdmin.PostAsJsonAsync("/admin/account/change-password",
                new { current_password = fixture.TestAdminPassword, new_password = "KataSandiBaru456", username = "admin" });
            Assert.Equal(HttpStatusCode.OK, changed.StatusCode);

            var (cookie2, csrf2) = await Phase2TestHelpers.LoginAsync(
                fixture.AnonymousHttpClient, "KataSandiBaru456", "admin");
            using var asAdmin = Phase2TestHelpers.AuthedClient(
                fixture.AnonymousHttpClient.BaseAddress, cookie2, csrf2);

            var deleted = await asAdmin.PostAsJsonAsync("/admin/accounts/delete",
                new { username = "admin" });
            Assert.Equal(HttpStatusCode.Conflict, deleted.StatusCode);
            Assert.Contains("WP-AUTH-011", await deleted.Content.ReadAsStringAsync());

            // Akun terakhir tetap ada dan tetap bisa login.
            var (cookie3, _) = await Phase2TestHelpers.LoginAsync(
                fixture.AnonymousHttpClient, "KataSandiBaru456", "admin");
            using var stillThere = Phase2TestHelpers.AuthedClient(
                fixture.AnonymousHttpClient.BaseAddress, cookie3, csrfToken: null);
            Assert.Equal(HttpStatusCode.OK, (await stillThere.GetAsync("/clients")).StatusCode);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task Account_ResetPassword_OtherAccount_Works()
    {
        var username = UniqueUsername("reset");
        const string oldPassword = "KataSandiLama123";
        const string newPassword = "KataSandiBaru123";
        // Fixture INLINE: reset hanya boleh oleh Admin utama — sesi legacy
        // tidak bisa lagi.
        var fixture = new TestFixture();
        await fixture.InitializeAsync();
        try
        {
            const string mainPassword = "KataSandiKepala123";
            var now = DateTimeOffset.UtcNow;
            fixture.SqliteStorage.UpsertAdminAccount(new AdminAccount(
                "kepala1", PasswordHasher.Hash(mainPassword), now, now, IsMainAdmin: true));
            var (cookie, csrf) = await Phase2TestHelpers.LoginAsync(
                fixture.AnonymousHttpClient, mainPassword, "kepala1");
            using var admin = Phase2TestHelpers.AuthedClient(
                fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);

            var created = await admin.PostAsJsonAsync("/admin/accounts",
                new { username, password = oldPassword });
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);

            var reset = await admin.PostAsJsonAsync("/admin/accounts/reset-password",
                new { username, new_password = newPassword });
            Assert.Equal(HttpStatusCode.OK, reset.StatusCode);

            // Kata sandi lama ditolak, kata sandi baru diterima.
            using var badClient = new HttpClient { BaseAddress = fixture.AnonymousHttpClient.BaseAddress };
            Assert.Equal(HttpStatusCode.Unauthorized,
                (await badClient.PostAsJsonAsync("/login", new { username, password = oldPassword })).StatusCode);

            var (cookie2, _) = await Phase2TestHelpers.LoginAsync(
                fixture.AnonymousHttpClient, newPassword, username);
            using var asUser = Phase2TestHelpers.AuthedClient(
                fixture.AnonymousHttpClient.BaseAddress, cookie2, csrfToken: null);
            Assert.Equal(HttpStatusCode.OK, (await asUser.GetAsync("/clients")).StatusCode);

            var entries = await AuditEntriesAsync(admin);
            Assert.Contains(entries, e => e.Action == $"mereset kata sandi akun {username}");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task Account_ResetPassword_OwnAccount_Returns400()
    {
        var username = UniqueUsername("sendiri");
        using var admin = await AdminClientAsync();
        var created = await admin.PostAsJsonAsync("/admin/accounts",
            new { username, password = "KataSandiSendiri123" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        var (cookie2, csrf2) = await Phase2TestHelpers.LoginAsync(
            _fixture.AnonymousHttpClient, "KataSandiSendiri123", username);
        using var asUser = Phase2TestHelpers.AuthedClient(
            _fixture.AnonymousHttpClient.BaseAddress, cookie2, csrf2);
        var reset = await asUser.PostAsJsonAsync("/admin/accounts/reset-password",
            new { username, new_password = "KataSandiBaru123" });
        Assert.Equal(HttpStatusCode.BadRequest, reset.StatusCode);
    }

    [Fact]
    public async Task ExportCsv_Download_IsAudited()
    {
        var clientId = $"pc-uji-csv-{Guid.NewGuid():N}";
        var line = new ActivityLine
        {
            Start = DateTimeOffset.Parse("2026-12-28T08:00:00.0000000+07:00"),
            End = DateTimeOffset.Parse("2026-12-28T08:05:00.0000000+07:00"),
            Dur = 300,
            State = ComputerState.ActiveApp,
            App = "excel.exe",
            Title = "Laporan.xlsx",
        };
        Assert.True(_fixture.SqliteStorage.InsertLine(clientId, line));

        using var admin = await AdminClientAsync();
        var resp = await admin.GetAsync("/admin/export.csv");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.StartsWith("text/csv", resp.Content.Headers.ContentType!.MediaType);
        Assert.Contains("workpulse-aktivitas-", resp.Content.Headers.ContentDisposition?.FileName ?? "");
        var csv = await resp.Content.ReadAsStringAsync();
        Assert.StartsWith("client_id,start,end,dur_seconds,state,app,title", csv);
        Assert.Contains(clientId, csv);
        Assert.Contains("excel.exe", csv);
        Assert.Contains("active_app", csv);
        Assert.Contains("Laporan.xlsx", csv);

        var entries = await AuditEntriesAsync(admin);
        Assert.Contains(entries, e => e.Action == "mengunduh data CSV");
    }

    [Fact]
    public async Task RecordPrint_IsAudited()
    {
        using var admin = await AdminClientAsync();
        var resp = await admin.PostAsJsonAsync("/admin/record-print", new { });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var entries = await AuditEntriesAsync(admin);
        Assert.Contains(entries, e => e.Action == "mencetak laporan");
    }

    [Fact]
    public async Task SettingsMeta_ReturnsRetentionValues()
    {
        using var admin = await AdminClientAsync();
        var resp = await admin.GetAsync("/admin/settings-meta");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        // Default fixture: retensi 90 hari; ringkasan
        // bulanan 12 bulan (nilai kebijakan).
        Assert.Equal(90, doc.RootElement.GetProperty("activity_retention_days").GetInt32());
        Assert.Equal(12, doc.RootElement.GetProperty("monthly_retention_months").GetInt32());
    }

    [Fact]
    public async Task Me_ReturnsSessionUsername()
    {
        // Sesi legacy (tanpa username) → null.
        var (cookie, csrf) = await Phase2TestHelpers.LoginAsync(
            _fixture.AnonymousHttpClient, _fixture.TestAdminPassword);
        using var legacyAdmin = Phase2TestHelpers.AuthedClient(
            _fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);
        var meLegacy = await legacyAdmin.GetAsync("/admin/me");
        Assert.Equal(HttpStatusCode.OK, meLegacy.StatusCode);
        using (var doc = JsonDocument.Parse(await meLegacy.Content.ReadAsStringAsync()))
        {
            Assert.True(doc.RootElement.TryGetProperty("username", out var u)
                && u.ValueKind == JsonValueKind.Null);
        }

        // Sesi akun DB → username-nya.
        var username = UniqueUsername("saya");
        var created = await legacyAdmin.PostAsJsonAsync("/admin/accounts",
            new { username, password = "KataSandiSaya123" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var (cookie2, _) = await Phase2TestHelpers.LoginAsync(
            _fixture.AnonymousHttpClient, "KataSandiSaya123", username);
        using var asUser = Phase2TestHelpers.AuthedClient(
            _fixture.AnonymousHttpClient.BaseAddress, cookie2, csrfToken: null);
        var meUser = await asUser.GetAsync("/admin/me");
        Assert.Equal(HttpStatusCode.OK, meUser.StatusCode);
        using (var doc = JsonDocument.Parse(await meUser.Content.ReadAsStringAsync()))
        {
            Assert.Equal(username, doc.RootElement.GetProperty("username").GetString());
        }
    }

    [Fact]
    public async Task SettingsEndpoints_WithoutSession_Returns401()
    {
        using var anon = new HttpClient { BaseAddress = _fixture.AnonymousHttpClient.BaseAddress };
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/admin/audit")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/admin/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/admin/settings-meta")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/admin/export.csv")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await anon.PostAsJsonAsync("/admin/record-print", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await anon.PostAsJsonAsync("/admin/accounts/delete", new { username = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await anon.PostAsJsonAsync("/admin/record-csv", new { })).StatusCode);
    }

    // ---- Unit tes NeutralizeFormula / CsvField (internal, InternalsVisibleTo) ----

    [Fact]
    public void CsvField_FormulaChars_AreNeutralized()
    {
        var tab = char.ConvertFromUtf32(9);
        var cr = char.ConvertFromUtf32(13);
        Assert.Equal("'=SUM(A1:A10)", SettingsEndpoints.CsvField("=SUM(A1:A10)"));
        Assert.Equal("'+100", SettingsEndpoints.CsvField("+100"));
        Assert.Equal("'-5", SettingsEndpoints.CsvField("-5"));
        Assert.Equal("'@1", SettingsEndpoints.CsvField("@1"));
        Assert.Equal("'|cmd", SettingsEndpoints.CsvField("|cmd"));
        Assert.Equal("'" + tab + "=SUM(A1:A10)", SettingsEndpoints.CsvField(tab + "=SUM(A1:A10)"));
        Assert.Equal("\"" + "'" + cr + "=SUM(A1:A10)" + "\"", SettingsEndpoints.CsvField(cr + "=SUM(A1:A10)"));
    }

    [Fact]
    public void CsvField_LeadingSpaces_HideFormulaThenNeutralize()
    {
        // Spasi di awal bisa disembunyikan karakter formula — setelah trim
        // spasi/tab, karakter formula di depan tetap ditutup.
        Assert.Equal("'  =SUM(A1:A10)", SettingsEndpoints.CsvField("  =SUM(A1:A10)"));
        Assert.Equal("'   +100", SettingsEndpoints.CsvField("   +100"));
        // Spasi tanpa karakter formula di depan tetap normal.
        Assert.Equal("  biasa", SettingsEndpoints.CsvField("  biasa"));
    }

    [Fact]
    public void CsvField_NormalValues_Unchanged()
    {
        Assert.Equal("Laporan.xlsx", SettingsEndpoints.CsvField("Laporan.xlsx"));
        Assert.Equal("PC-01", SettingsEndpoints.CsvField("PC-01"));
        Assert.Equal("", SettingsEndpoints.CsvField(""));
    }

    [Fact]
    public void CsvField_CommaQuoteNewline_StillQuoted()
    {
        Assert.Equal("\"a,b\"", SettingsEndpoints.CsvField("a,b"));
        Assert.Equal("\"a\"\"b\"", SettingsEndpoints.CsvField("a\"b"));
        Assert.Equal("\"a\nb\"", SettingsEndpoints.CsvField("a\nb"));
    }

    [Fact]
    public void CsvField_FormulaWithComma_QuotedAfterNeutralize()
    {
        // Nilai diawali = dan mengandung koma → diberi awalan ' lalu dikutip.
        var r = SettingsEndpoints.CsvField("=SUM(A1:A10),extra");
        Assert.StartsWith("\"'=", r);
    }

    [Fact]
    public async Task RecordCsv_IsAudited()
    {
        using var admin = await AdminClientAsync();
        var resp = await admin.PostAsJsonAsync("/admin/record-csv",
            new { type = "laporan", name = "7 hari terakhir" });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var entries = await AuditEntriesAsync(admin);
        Assert.Contains(entries, e => e.Action == "mengunduh CSV laporan (7 hari terakhir)");
    }

    [Fact]
    public async Task ExportCsv_TitleFormula_IsNeutralized()
    {
        var clientId = $"pc-uji-formula-{Guid.NewGuid():N}";
        var line = new ActivityLine
        {
            Start = DateTimeOffset.Parse("2026-12-28T08:00:00.0000000+07:00"),
            End = DateTimeOffset.Parse("2026-12-28T08:05:00.0000000+07:00"),
            Dur = 300,
            State = ComputerState.ActiveApp,
            App = "excel.exe",
            Title = "=SUM(A1:A10)",
        };
        Assert.True(_fixture.SqliteStorage.InsertLine(clientId, line));

        using var admin = await AdminClientAsync();
        var resp = await admin.GetAsync("/admin/export.csv");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var csv = await resp.Content.ReadAsStringAsync();
        // Nilai judul diawali ' (netralisasi), tidak dieksekusi sebagai formula.
        Assert.Contains("'=SUM(A1:A10)", csv);
    }
}
