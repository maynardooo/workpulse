using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Net.Http.Json;
using WorkPulse.Server.Auth;
using Xunit;

namespace WorkPulse.Server.Tests;

/// <summary>
/// Tes upload paket update Agent lewat dashboard (rilis v1.0.0, Agent saja):
/// alur Unggah -&gt; Verifikasi -&gt; Update Now (WP-UPD-008/011), publish,
/// rollback, dan otorisasi. Mengikuti pola UpdateManifestTests: fixture
/// INLINE sendiri per tes supaya ./data/updates/ tidak mengganggu tes lain.
/// </summary>
public class AgentUpdateUploadTests : IClassFixture<TestFixture>
{
    private readonly TestFixture _fixture;

    public AgentUpdateUploadTests(TestFixture fixture)
    {
        _fixture = fixture;
    }

    private static async Task<TestFixture> NewFixtureAsync()
    {
        var fixture = new TestFixture();
        await fixture.InitializeAsync();
        return fixture;
    }

    private static byte[] BuildZip(params (string Name, byte[] Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = archive.CreateEntry(name);
                using var entryStream = entry.Open();
                entryStream.Write(content);
            }
        }

        return ms.ToArray();
    }

    private static string Sha256Hex(byte[] bytes)
        => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static MultipartFormDataContent UploadContent(string version, string sha256, byte[] zipBytes)
    {
        return new MultipartFormDataContent
        {
            { new StringContent(version), "version" },
            { new StringContent(sha256), "sha256" },
            { new ByteArrayContent(zipBytes), "file", "WorkPulseAgent-" + version + ".zip" },
        };
    }

    private static async Task<JsonDocument> UploadAsync(HttpClient client, string version, string sha256, byte[] zipBytes)
    {
        var resp = await client.PostAsync("/admin/updates/upload", UploadContent(version, sha256, zipBytes));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        return JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
    }

    // Publish/rollback hanya Admin utama: buat akun, jadikan utama lewat
    // service, login sebagai akun itu.
    private static async Task<HttpClient> MainAdminClientAsync(TestFixture fixture)
    {
        var username = "utama-" + Guid.NewGuid().ToString("N")[..12];
        var created = await fixture.HttpClient.PostAsJsonAsync("/admin/accounts",
            new { username, password = "KataSandiUtama123" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        new AdminAccountService(fixture.SqliteStorage).SetMainAdmin(username);
        var (cookie, csrf) = await Phase2TestHelpers.LoginAsync(
            fixture.AnonymousHttpClient, "KataSandiUtama123", username);
        return Phase2TestHelpers.AuthedClient(fixture.AnonymousHttpClient.BaseAddress, cookie, csrf);
    }

    private static StringContent VersionBody(string version)
        => new("{\"version\":\"" + version + "\"}", Encoding.UTF8, "application/json");

    [Fact]
    public async Task Upload_ValidZip_ReturnsStaged_NotVerified()
    {
        var fixture = await NewFixtureAsync();
        try
        {
            var zip = BuildZip(("WorkPulseAgent.exe", Encoding.UTF8.GetBytes("fake-agent")));
            var sha = Sha256Hex(zip);
            using var doc = await UploadAsync(fixture.HttpClient, "1.0.50", sha, zip);
            var root = doc.RootElement;
            Assert.True(root.GetProperty("ok").GetBoolean());
            Assert.Equal("1.0.50", root.GetProperty("version").GetString());
            Assert.Equal(sha, root.GetProperty("sha256_computed").GetString());
            Assert.True(root.GetProperty("sha256_match").GetBoolean());
            Assert.False(root.GetProperty("verified").GetBoolean());

            // Status staged bisa dibaca lagi (dashboard sesudah refresh).
            var staged = await fixture.HttpClient.GetAsync("/admin/updates/staged/1.0.50");
            Assert.Equal(HttpStatusCode.OK, staged.StatusCode);
            using var stagedDoc = JsonDocument.Parse(await staged.Content.ReadAsStringAsync());
            Assert.False(stagedDoc.RootElement.GetProperty("verified").GetBoolean());
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task Upload_WrongSha_UploadOk_VerifyFails_WpUpd008_PublishBlocked()
    {
        var fixture = await NewFixtureAsync();
        try
        {
            var zip = BuildZip(("WorkPulseAgent.exe", Encoding.UTF8.GetBytes("fake-agent")));
            // SHA yang diharapkan sengaja salah: unggah tetap 200.
            var wrongSha = new string('0', 64);
            using var doc = await UploadAsync(fixture.HttpClient, "1.0.50", wrongSha, zip);
            Assert.False(doc.RootElement.GetProperty("sha256_match").GetBoolean());

            // Verifikasi gagal dengan pesan persis.
            var verify = await fixture.HttpClient.PostAsync("/admin/updates/verify", VersionBody("1.0.50"));
            Assert.Equal(HttpStatusCode.BadRequest, verify.StatusCode);
            var verifyBody = await verify.Content.ReadAsStringAsync();
            Assert.Contains("SHA 256 Gagal, keamanan file diragukan", verifyBody);
            Assert.Contains("WP-UPD-008", verifyBody);

            // Sesi legacy tidak boleh publish sama sekali.
            var legacyPublish = await fixture.HttpClient.PostAsync("/admin/updates/publish", VersionBody("1.0.50"));
            Assert.Equal(HttpStatusCode.Forbidden, legacyPublish.StatusCode);

            // Update Now tetap mati: publish ditolak karena belum terverifikasi.
            using var main = await MainAdminClientAsync(fixture);
            var publish = await main.PostAsync("/admin/updates/publish", VersionBody("1.0.50"));
            Assert.Equal(HttpStatusCode.BadRequest, publish.StatusCode);
            Assert.Contains("WP-UPD-011", await publish.Content.ReadAsStringAsync());
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task UploadVerifyPublish_Flow_ServesManifestAndPackage()
    {
        var fixture = await NewFixtureAsync();
        try
        {
            var zip = BuildZip(("WorkPulseAgent.exe", Encoding.UTF8.GetBytes("fake-agent-1.0.50")));
            var sha = Sha256Hex(zip);
            using var _ = await UploadAsync(fixture.HttpClient, "1.0.50", sha, zip);

            var verify = await fixture.HttpClient.PostAsync("/admin/updates/verify", VersionBody("1.0.50"));
            Assert.Equal(HttpStatusCode.OK, verify.StatusCode);

            using var main = await MainAdminClientAsync(fixture);
            var publish = await main.PostAsync("/admin/updates/publish", VersionBody("1.0.50"));
            Assert.Equal(HttpStatusCode.OK, publish.StatusCode);

            // Manifest melayani versi baru + paket bisa diunduh client.
            var manifest = await fixture.HttpClient.GetAsync("/client/updates/manifest");
            Assert.Equal(HttpStatusCode.OK, manifest.StatusCode);
            using var doc = JsonDocument.Parse(await manifest.Content.ReadAsStringAsync());
            Assert.Equal("1.0.50", doc.RootElement.GetProperty("version").GetString());
            Assert.Equal(sha, doc.RootElement.GetProperty("agent").GetProperty("sha256").GetString());
            Assert.Equal("1.0.50", doc.RootElement.GetProperty("min_service_version").GetString());

            var package = await fixture.HttpClient.GetAsync("/client/updates/package/1.0.50");
            Assert.Equal(HttpStatusCode.OK, package.StatusCode);
            Assert.Equal(zip, await package.Content.ReadAsByteArrayAsync());

            // Daftar published berisi versi ini (pilihan rollback).
            var published = await fixture.HttpClient.GetAsync("/admin/updates/published");
            Assert.Equal(HttpStatusCode.OK, published.StatusCode);
            Assert.Contains("1.0.50", await published.Content.ReadAsStringAsync());
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task Upload_ZipSlipEntry_Returns400_WpUpd011()
    {
        var fixture = await NewFixtureAsync();
        try
        {
            var zip = BuildZip(("../evil.txt", Encoding.UTF8.GetBytes("evil")));
            var sha = Sha256Hex(zip);
            var resp = await fixture.HttpClient.PostAsync(
                "/admin/updates/upload", UploadContent("1.0.50", sha, zip));
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
            Assert.Contains("WP-UPD-011", await resp.Content.ReadAsStringAsync());
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task Upload_BadVersionOrSha_Returns400_WpUpd011()
    {
        var fixture = await NewFixtureAsync();
        try
        {
            var zip = BuildZip(("WorkPulseAgent.exe", Encoding.UTF8.GetBytes("fake-agent")));
            var sha = Sha256Hex(zip);

            var badVersion = await fixture.HttpClient.PostAsync(
                "/admin/updates/upload", UploadContent("1.0", sha, zip));
            Assert.Equal(HttpStatusCode.BadRequest, badVersion.StatusCode);
            Assert.Contains("WP-UPD-011", await badVersion.Content.ReadAsStringAsync());

            var badSha = await fixture.HttpClient.PostAsync(
                "/admin/updates/upload", UploadContent("1.0.50", "bukan-hash", zip));
            Assert.Equal(HttpStatusCode.BadRequest, badSha.StatusCode);
            Assert.Contains("WP-UPD-011", await badSha.Content.ReadAsStringAsync());
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task Rollback_ToPreviousVersion_RestoresManifest()
    {
        var fixture = await NewFixtureAsync();
        try
        {
            using var main = await MainAdminClientAsync(fixture);
            foreach (var version in new[] { "1.0.50", "1.0.51" })
            {
                var zip = BuildZip(("WorkPulseAgent.exe", Encoding.UTF8.GetBytes("fake-agent-" + version)));
                using var _ = await UploadAsync(fixture.HttpClient, version, Sha256Hex(zip), zip);
                var verify = await fixture.HttpClient.PostAsync("/admin/updates/verify", VersionBody(version));
                Assert.Equal(HttpStatusCode.OK, verify.StatusCode);
                var publish = await main.PostAsync("/admin/updates/publish", VersionBody(version));
                Assert.Equal(HttpStatusCode.OK, publish.StatusCode);
            }

            var rollback = await main.PostAsync("/admin/updates/rollback", VersionBody("1.0.50"));
            Assert.Equal(HttpStatusCode.OK, rollback.StatusCode);

            var manifest = await fixture.HttpClient.GetAsync("/client/updates/manifest");
            Assert.Equal(HttpStatusCode.OK, manifest.StatusCode);
            using var doc = JsonDocument.Parse(await manifest.Content.ReadAsStringAsync());
            Assert.Equal("1.0.50", doc.RootElement.GetProperty("version").GetString());

            // Rollback ke versi yang tidak pernah diterbitkan -> 400.
            var unknown = await main.PostAsync("/admin/updates/rollback", VersionBody("9.9.9"));
            Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task Upload_WithoutSession_Returns401()
    {
        using var anon = new HttpClient { BaseAddress = _fixture.AnonymousHttpClient.BaseAddress };
        var zip = BuildZip(("WorkPulseAgent.exe", Encoding.UTF8.GetBytes("fake-agent")));
        var resp = await anon.PostAsync(
            "/admin/updates/upload", UploadContent("1.0.50", Sha256Hex(zip), zip));
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
    }

    [Fact]
    public async Task Upload_WithSession_WithoutCsrf_Returns403()
    {
        var (cookie, _) = await Phase2TestHelpers.LoginAsync(
            _fixture.AnonymousHttpClient, _fixture.TestAdminPassword);
        using var admin = Phase2TestHelpers.AuthedClient(
            _fixture.AnonymousHttpClient.BaseAddress, cookie, csrfToken: null);
        var zip = BuildZip(("WorkPulseAgent.exe", Encoding.UTF8.GetBytes("fake-agent")));
        var resp = await admin.PostAsync(
            "/admin/updates/upload", UploadContent("1.0.50", Sha256Hex(zip), zip));
        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
    }

    [Fact]
    public async Task GetStaged_UnknownVersion_Returns404()
    {
        var fixture = await NewFixtureAsync();
        try
        {
            var resp = await fixture.HttpClient.GetAsync("/admin/updates/staged/9.9.9");
            Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }
}
