using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WorkPulse.Server.Auth;
using WorkPulse.Server.Services;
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


    // Kunci uji signed update (bukan kunci rilis).
    private static readonly ECDsa TestKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private static byte[] SignZip(byte[] zipBytes, string version, long sequence, string kind = "update")
    {
        var entries = new List<(string, byte[])>();
        using (var ms = new MemoryStream(zipBytes))
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Read))
        {
            foreach (var e in archive.Entries.Where(e => !e.FullName.EndsWith('/')))
            {
                using var s = e.Open(); using var m = new MemoryStream(); s.CopyTo(m);
                entries.Add((e.FullName.Replace('\\', '/'), m.ToArray()));
            }
        }
        var now = DateTimeOffset.UtcNow;
        var payload = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?>
        {
            ["schema"] = 1,
            ["product"] = "WorkPulse.Agent",
            ["kind"] = kind,
            ["version"] = version,
            ["sequence"] = sequence,
            ["min_service_version"] = "1.0.0",
            ["issued_at"] = now.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            ["expires_at"] = now.AddDays(180).ToString("yyyy-MM-ddTHH:mm:ssZ"),
            ["key_id"] = "test-key",
            ["files"] = entries.OrderBy(e => e.Item1, StringComparer.Ordinal).Select(e =>
                new Dictionary<string, object?>
                {
                    ["path"] = e.Item1,
                    ["size"] = e.Item2.Length,
                    ["sha256"] = Convert.ToHexString(SHA256.HashData(e.Item2)).ToLowerInvariant()
                }).ToList(),
        });
        var signed = Encoding.ASCII.GetBytes("WorkPulse.AgentUpdate.v1\n").Concat(payload).ToArray();
        var sig = TestKey.SignData(signed, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        using var outMs = new MemoryStream();
        using (var archive = new ZipArchive(outMs, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries.Concat(new[]
                { ("META-INF/workpulse-update.json", payload), ("META-INF/workpulse-update.sig", sig) }))
            {
                var entry = archive.CreateEntry(name);
                using var s = entry.Open(); s.Write(content);
            }
        }
        return outMs.ToArray();
    }
    private static Dictionary<string, string> TestPublicKeys() => new()
    { ["test-key"] = Convert.ToBase64String(TestKey.ExportSubjectPublicKeyInfo()) };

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
    public async Task Upload_PackageOver30Mb_ReturnsStaged()
    {
        // Regresi rc3: paket Agent ~37 MB melebihi batas body bawaan
        // Kestrel 30 MB sehingga unggah gagal 500.
        var fixture = await NewFixtureAsync();
        try
        {
            var payload = new byte[31 * 1024 * 1024];
            RandomNumberGenerator.Fill(payload);
            var zip = BuildZip(("WorkPulseAgent.exe", payload));
            Assert.True(zip.Length > 30_000_000);
            using var doc = await UploadAsync(fixture.HttpClient, "1.0.50", Sha256Hex(zip), zip);
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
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
            AgentUpdateUploadService.TestPublicKeysOverride = TestPublicKeys();
            var zip = SignZip(BuildZip(("WorkPulseAgent.exe", Encoding.UTF8.GetBytes("fake-agent-1.0.50"))), "1.0.50", 1);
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
            Assert.Equal("1.0.0", doc.RootElement.GetProperty("min_service_version").GetString());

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
            AgentUpdateUploadService.TestPublicKeysOverride = TestPublicKeys();
            using var main = await MainAdminClientAsync(fixture);
            foreach (var (version, seq) in new[] { ("1.0.50", 1L), ("1.0.51", 2L) })
            {
                var zip = SignZip(BuildZip(("WorkPulseAgent.exe", Encoding.UTF8.GetBytes("fake-agent-" + version))), version, seq);
                using var _ = await UploadAsync(fixture.HttpClient, version, Sha256Hex(zip), zip);
                var verify = await fixture.HttpClient.PostAsync("/admin/updates/verify", VersionBody(version));
                Assert.Equal(HttpStatusCode.OK, verify.StatusCode);
                var publish = await main.PostAsync("/admin/updates/publish", VersionBody(version));
                Assert.Equal(HttpStatusCode.OK, publish.StatusCode);
            }

            // Paket lama diputar ulang ditolak anti-replay (sequence lama).
            var rollback = await main.PostAsync("/admin/updates/rollback", VersionBody("1.0.50"));
            Assert.Equal(HttpStatusCode.BadRequest, rollback.StatusCode);
            Assert.Contains("WP-UPD-012", await rollback.Content.ReadAsStringAsync());

            // Rollback sah = paket rollback bertanda tangan sequence lebih tinggi.
            var rbZip = SignZip(BuildZip(("WorkPulseAgent.exe", Encoding.UTF8.GetBytes("fake-agent-1.0.50"))), "1.0.50", 3, "rollback");
            using var _rb = await UploadAsync(fixture.HttpClient, "1.0.50", Sha256Hex(rbZip), rbZip);
            Assert.Equal(HttpStatusCode.OK, (await fixture.HttpClient.PostAsync("/admin/updates/verify", VersionBody("1.0.50"))).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await main.PostAsync("/admin/updates/publish", VersionBody("1.0.50"))).StatusCode);

            var manifest = await fixture.HttpClient.GetAsync("/client/updates/manifest");
            Assert.Equal(HttpStatusCode.OK, manifest.StatusCode);
            using var doc = JsonDocument.Parse(await manifest.Content.ReadAsStringAsync());
            Assert.Equal("1.0.50", doc.RootElement.GetProperty("version").GetString());
            Assert.Equal("rollback", doc.RootElement.GetProperty("kind").GetString());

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
    public async Task Upload_Unsigned_VerifyFails_WpUpd012()
    {
        var fixture = await NewFixtureAsync();
        try
        {
            AgentUpdateUploadService.TestPublicKeysOverride = TestPublicKeys();
            var zip = BuildZip(("WorkPulseAgent.exe", Encoding.UTF8.GetBytes("fake-agent")));
            using var _ = await UploadAsync(fixture.HttpClient, "1.0.50", Sha256Hex(zip), zip);
            var verify = await fixture.HttpClient.PostAsync("/admin/updates/verify", VersionBody("1.0.50"));
            Assert.Equal(HttpStatusCode.BadRequest, verify.StatusCode);
            var body = await verify.Content.ReadAsStringAsync();
            Assert.Contains("Tanda tangan paket tidak valid, keamanan file diragukan", body);
            Assert.Contains("WP-UPD-012", body);
        }
        finally { await fixture.DisposeAsync(); }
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
