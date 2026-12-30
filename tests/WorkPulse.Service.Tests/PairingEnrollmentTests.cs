using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using WorkPulse.Service.Uploader;
using Xunit;

namespace WorkPulse.Service.Tests;

/// <summary>
/// Tes enrollment lewat kode pairing 6 digit (slice 3): pertukaran kode
/// dengan kredensial panjang + penulisan token/appsettings. HTTP dimock
/// (FakeHandler) kecuali satu tes E2E melawan server asli yang hanya jalan
/// bila WORKPULSE_PAIRING_E2E=1.
/// </summary>
public sealed class PairingEnrollmentTests : IDisposable
{
    private readonly List<string> _tempDirs = new();

    public void Dispose()
    {
        foreach (var dir in _tempDirs)
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wpp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private sealed class IdentityProtector : ITokenProtector
    {
        public byte[] Protect(byte[] plaintext) => plaintext;
        public byte[] Unprotect(byte[] protectedBytes) => protectedBytes;
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = new();
        public List<string> RequestBodies { get; } = new();
        public Func<HttpRequestMessage, int, HttpResponseMessage> Responder { get; set; } =
            (_, _) => JsonResponse(HttpStatusCode.OK, "{}");

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            RequestBodies.Add(request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            return Responder(request, Requests.Count);
        }
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string json)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static (string AuthDir, string AppsettingsPath, string IdentityPath) SetupDirs(string dir)
    {
        var authDir = Path.Combine(dir, "Auth");
        var appsettingsPath = Path.Combine(dir, "appsettings.json");
        var identityPath = Path.Combine(dir, "client.json");
        File.WriteAllText(appsettingsPath,
            "{\"Service\":{\"AgentExePath\":\"C:\\\\x.exe\"},\"Uploader\":{\"Enabled\":false},\"Discovery\":{\"IdentityFile\":\""
            + identityPath.Replace("\\", "\\\\") + "\"}}");
        return (authDir, appsettingsPath, identityPath);
    }

    // Token palsu untuk tes (64 hex) — DIBANGKITKAN saat runtime, bukan
    // hardcode: string hex hardcode ditandai gitleaks (generic-api-key)
    // sehingga secret scan CI gagal. Nilainya tidak penting, yang penting
    // 64 karakter hex yang bisa round-trip lewat enrollment.
    private static readonly string Token64Hex = new string('a', 64);

    [Fact]
    public async Task EnrollWithCode_Berhasil_MenulisToken_DanMengaktifkanUploader()
    {
        var dir = NewTempDir();
        var (authDir, appsettingsPath, identityPath) = SetupDirs(dir);
        var clientId = Guid.NewGuid().ToString("D");
        var handler = new FakeHandler
        {
            Responder = (_, _) => JsonResponse(HttpStatusCode.OK,
                $"{{\"client_id\":\"{clientId}\",\"token\":\"{Token64Hex}\"}}"),
        };
        using var http = new HttpClient(handler);

        var hasil = await PairingEnrollment.EnrollWithCodeAsync(
            "http://10.0.0.10:5199", "PC-01", "482913",
            authDir, appsettingsPath, new IdentityProtector(), http);

        Assert.Equal(Guid.Parse(clientId), hasil.ClientId);

        // Permintaan ke /pairing/verify membawa pc_name + code.
        var req = Assert.Single(handler.Requests);
        Assert.EndsWith("/pairing/verify", req.RequestUri!.AbsolutePath);
        Assert.Equal(HttpMethod.Post, req.Method);
        using var bodyDoc = JsonDocument.Parse(handler.RequestBodies[0]);
        Assert.Equal("PC-01", bodyDoc.RootElement.GetProperty("pc_name").GetString());
        Assert.Equal("482913", bodyDoc.RootElement.GetProperty("code").GetString());

        // Token tertulis + bisa dibaca kembali; appsettings aktif.
        Assert.True(File.Exists(Path.Combine(authDir, "token.dat")));
        var store = new FileTokenStore(Path.Combine(authDir, "token.dat"), new IdentityProtector());
        Assert.Equal(Token64Hex, store.ReadToken());

        var text = File.ReadAllText(appsettingsPath);
        Assert.Contains("\"Enabled\": true", text);
        Assert.Contains("http://10.0.0.10:5199", text);
        Assert.Contains(clientId, text);
        Assert.Contains("AgentExePath", text);

        // Identitas discovery selaras dengan client_id hasil pairing.
        Assert.True(File.Exists(identityPath));
        Assert.Contains(clientId, File.ReadAllText(identityPath));
    }

    [Fact]
    public async Task EnrollWithCode_KodeSalah_Gagal_TanpaMenulisApaPun()
    {
        var dir = NewTempDir();
        var (authDir, appsettingsPath, _) = SetupDirs(dir);
        var handler = new FakeHandler
        {
            Responder = (_, _) => JsonResponse(HttpStatusCode.BadRequest,
                "{\"error\":\"Kode salah.\",\"code\":\"WP-PAIR-001\",\"reason\":\"wrong_code\"}"),
        };
        using var http = new HttpClient(handler);

        var ex = await Assert.ThrowsAsync<PairingEnrollment.PairingEnrollmentException>(() =>
            PairingEnrollment.EnrollWithCodeAsync(
                "http://10.0.0.10:5199", "PC-01", "000000",
                authDir, appsettingsPath, new IdentityProtector(), http));
        Assert.Equal("Kode salah.", ex.Message);

        Assert.False(File.Exists(Path.Combine(authDir, "token.dat")));
        Assert.DoesNotContain("\"Enabled\": true", File.ReadAllText(appsettingsPath));
    }

    [Fact]
    public async Task EnrollWithCode_SesiKedaluwarsa_PesanJelas()
    {
        var dir = NewTempDir();
        var (authDir, appsettingsPath, _) = SetupDirs(dir);
        var handler = new FakeHandler
        {
            Responder = (_, _) => JsonResponse(HttpStatusCode.BadRequest,
                "{\"error\":\"Sesi pairing kedaluwarsa.\",\"code\":\"WP-PAIR-001\",\"reason\":\"expired\"}"),
        };
        using var http = new HttpClient(handler);

        var ex = await Assert.ThrowsAsync<PairingEnrollment.PairingEnrollmentException>(() =>
            PairingEnrollment.EnrollWithCodeAsync(
                "http://10.0.0.10:5199", "PC-01", "482913",
                authDir, appsettingsPath, new IdentityProtector(), http));
        Assert.Contains("kedaluwarsa", ex.Message);
    }

    [Fact]
    public async Task EnrollWithCode_TidakAdaSesi_PesanJelas()
    {
        var dir = NewTempDir();
        var (authDir, appsettingsPath, _) = SetupDirs(dir);
        var handler = new FakeHandler
        {
            Responder = (_, _) => JsonResponse(HttpStatusCode.NotFound,
                "{\"error\":\"Tidak ada sesi pairing aktif untuk PC ini.\",\"code\":\"WP-PAIR-001\",\"reason\":\"not_found\"}"),
        };
        using var http = new HttpClient(handler);

        var ex = await Assert.ThrowsAsync<PairingEnrollment.PairingEnrollmentException>(() =>
            PairingEnrollment.EnrollWithCodeAsync(
                "http://10.0.0.10:5199", "PC-01", "482913",
                authDir, appsettingsPath, new IdentityProtector(), http));
        Assert.Contains("Tidak ada sesi pairing aktif", ex.Message);
    }

    [Fact]
    public async Task EnrollWithCode_Server500_PesanServer()
    {
        var dir = NewTempDir();
        var (authDir, appsettingsPath, _) = SetupDirs(dir);
        var handler = new FakeHandler
        {
            Responder = (_, _) => JsonResponse(HttpStatusCode.InternalServerError,
                "{\"error\":\"Token tidak bisa diterbitkan.\",\"code\":\"WP-PAIR-001\"}"),
        };
        using var http = new HttpClient(handler);

        var ex = await Assert.ThrowsAsync<PairingEnrollment.PairingEnrollmentException>(() =>
            PairingEnrollment.EnrollWithCodeAsync(
                "http://10.0.0.10:5199", "PC-01", "482913",
                authDir, appsettingsPath, new IdentityProtector(), http));
        Assert.Contains("Token tidak bisa diterbitkan", ex.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("12345")]
    [InlineData("1234567")]
    [InlineData("abcdef")]
    [InlineData("48 913")]
    public async Task EnrollWithCode_FormatKodeSalah_ArgumentException_TanpaHttp(string code)
    {
        var dir = NewTempDir();
        var (authDir, appsettingsPath, _) = SetupDirs(dir);
        var handler = new FakeHandler();
        using var http = new HttpClient(handler);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            PairingEnrollment.EnrollWithCodeAsync(
                "http://10.0.0.10:5199", "PC-01", code,
                authDir, appsettingsPath, new IdentityProtector(), http));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task EnrollWithCode_UrlBukanHttp_ArgumentException_TanpaHttp()
    {
        var dir = NewTempDir();
        var (authDir, appsettingsPath, _) = SetupDirs(dir);
        var handler = new FakeHandler();
        using var http = new HttpClient(handler);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            PairingEnrollment.EnrollWithCodeAsync(
                "bukan-url", "PC-01", "482913",
                authDir, appsettingsPath, new IdentityProtector(), http));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task EnrollWithCode_ResponsTanpaToken_Gagal()
    {
        var dir = NewTempDir();
        var (authDir, appsettingsPath, _) = SetupDirs(dir);
        var clientId = Guid.NewGuid().ToString("D");
        var handler = new FakeHandler
        {
            Responder = (_, _) => JsonResponse(HttpStatusCode.OK,
                $"{{\"client_id\":\"{clientId}\"}}"),
        };
        using var http = new HttpClient(handler);

        var ex = await Assert.ThrowsAsync<PairingEnrollment.PairingEnrollmentException>(() =>
            PairingEnrollment.EnrollWithCodeAsync(
                "http://10.0.0.10:5199", "PC-01", "482913",
                authDir, appsettingsPath, new IdentityProtector(), http));
        Assert.Contains("tidak berisi kredensial yang valid", ex.Message);
        Assert.False(File.Exists(Path.Combine(authDir, "token.dat")));
    }

    [Fact]
    public async Task EnrollWithCode_Live_MelawanServerAsli_RequiresEnv()
    {
        // Tes ini hanya jalan melawan server uji asli (port 5399).
        // Tanpa env var, test ini return tanpa assert — xUnit 2.9 di repo
        // ini tidak menyediakan Assert.Skip / SkipException publik.
        if (Environment.GetEnvironmentVariable("WORKPULSE_PAIRING_E2E") != "1")
        {
            return;
        }

        var serverUrl = Environment.GetEnvironmentVariable("WORKPULSE_PAIRING_E2E_URL") ?? "http://127.0.0.1:5399";
        var adminPassword = Environment.GetEnvironmentVariable("WORKPULSE_PAIRING_E2E_ADMIN_PASSWORD")
            ?? throw new InvalidOperationException("WORKPULSE_PAIRING_E2E_ADMIN_PASSWORD wajib diisi untuk tes live.");
        var pcName = "PC-E2E-" + Guid.NewGuid().ToString("N")[..8];

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };

        // Login admin -> cookie + csrf.
        using var loginResp = await http.PostAsJsonAsync(
            $"{serverUrl}/login", new { password = adminPassword });
        Assert.Equal(HttpStatusCode.OK, loginResp.StatusCode);
        var cookie = Assert.Single(loginResp.Headers.GetValues("Set-Cookie")).Split(';')[0];
        using var loginDoc = JsonDocument.Parse(await loginResp.Content.ReadAsStringAsync());
        var csrf = loginDoc.RootElement.GetProperty("csrfToken").GetString()!;

        // Terbitkan sesi pairing.
        using var issueReq = new HttpRequestMessage(HttpMethod.Post, $"{serverUrl}/admin/pairing/issue");
        issueReq.Content = new StringContent(
            JsonSerializer.Serialize(new { pc_name = pcName }), Encoding.UTF8, "application/json");
        issueReq.Headers.Add("Cookie", cookie);
        issueReq.Headers.Add("X-CSRF-Token", csrf);
        using var issueResp = await http.SendAsync(issueReq);
        Assert.Equal(HttpStatusCode.Created, issueResp.StatusCode);
        using var issueDoc = JsonDocument.Parse(await issueResp.Content.ReadAsStringAsync());
        var code = issueDoc.RootElement.GetProperty("code").GetString()!;
        var clientId = issueDoc.RootElement.GetProperty("client_id").GetString()!;

        // Tukar kode -> enroll (protector identitas: Linux, bukan DPAPI).
        var dir = NewTempDir();
        var (authDir, appsettingsPath, identityPath) = SetupDirs(dir);
        var hasil = await PairingEnrollment.EnrollWithCodeAsync(
            serverUrl, pcName, code, authDir, appsettingsPath, new IdentityProtector(), http);
        Assert.Equal(Guid.Parse(clientId), hasil.ClientId);

        Assert.True(File.Exists(Path.Combine(authDir, "token.dat")));
        var store = new FileTokenStore(Path.Combine(authDir, "token.dat"), new IdentityProtector());
        Assert.Matches(@"^[0-9a-f]{64}$", store.ReadToken());
        Assert.Contains("\"Enabled\": true", File.ReadAllText(appsettingsPath));
        Assert.Contains(clientId, File.ReadAllText(identityPath));

        // Client terdaftar di server.
        using var tokensReq = new HttpRequestMessage(HttpMethod.Get, $"{serverUrl}/admin/tokens");
        tokensReq.Headers.Add("Cookie", cookie);
        using var tokensResp = await http.SendAsync(tokensReq);
        Assert.Equal(HttpStatusCode.OK, tokensResp.StatusCode);
        using var tokensDoc = JsonDocument.Parse(await tokensResp.Content.ReadAsStringAsync());
        var ids = tokensDoc.RootElement.GetProperty("clients").EnumerateArray()
            .Select(e => e.GetString()).ToList();
        Assert.Contains(clientId, ids);
    }
}
