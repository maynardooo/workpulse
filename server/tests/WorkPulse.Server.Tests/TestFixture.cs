using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using WorkPulse.Server;
using WorkPulse.Server.Auth;
using WorkPulse.Server.Services;
using Xunit;

namespace WorkPulse.Server.Tests;

/// <summary>
/// Fixture shared untuk semua test integration. Membuat data root sementara
/// dan tokens.json dengan client test yang diketahui.
/// </summary>
public sealed class TestFixture : IAsyncLifetime
{
    public string DataRoot { get; private set; } = string.Empty;
    public string TokensFile { get; private set; } = string.Empty;
    public WorkPulse.Server.Storage.SqliteStorage SqliteStorage { get; private set; } = null!;
    /// <summary>Waktu server fixture (singleton yang sama dipakai endpoint)
    /// — tes menghitung tanggal dari zona ini supaya konsisten zona apa pun
    /// zona lokal runner (UTC di GitHub, WIB di viculus).</summary>
    public IServerTime ServerTime { get; private set; } = null!;
    public string TestClientId { get; } = "test-client-1";
    public string TestToken { get; } = "test-secret-token-abc123";
    public string TestTokenHash { get; private set; } = string.Empty;

    /// <summary>Kata sandi admin TEST — di-generate per fixture, bukan password
    /// asli apa pun. Hash-nya diset ke env var sebelum ConfigureServices
    /// (supaya login legacy jalan di tes; tanpa hash, login legacy tidak
    /// tersedia).</summary>
    public string TestAdminPassword { get; } = $"test-admin-{Guid.NewGuid():N}";
    public string TestAdminPasswordHash { get; private set; } = string.Empty;

    /// <summary>Jam tetap fixture untuk PairingStore: kode pairing berganti
    /// tiap jendela 30 detik jam nyata, jadi issue->verify yang menyeberang
    /// batas jendela membuat tes merah acak. Dengan jam tetap kode tidak
    /// pernah berganti di tengah tes.</summary>
    public DateTimeOffset PairingNow { get; } = DateTimeOffset.UtcNow;

    private WebApplication? _app;
    private readonly Dictionary<string, string?> _envBefore = new();

    public HttpClient HttpClient { get; private set; } = null!;
    public HttpClient AnonymousHttpClient { get; private set; } = null!;

    /// <summary>Token CSRF sesi admin fixture (dari POST /login di
    /// InitializeAsync) — dikirim sebagai header X-CSRF-Token di HttpClient.</summary>
    public string TestCsrfToken { get; private set; } = string.Empty;

    public async Task InitializeAsync()
    {
        DataRoot = Path.Combine(Path.GetTempPath(), $"workpulse-test-{Guid.NewGuid():N}");
        TokensFile = Path.Combine(DataRoot, "tokens.json");

        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(TestToken));
        TestTokenHash = Convert.ToHexString(hashBytes).ToLowerInvariant();
        TestAdminPasswordHash = AdminAuthService.HashPassword(TestAdminPassword);

        Directory.CreateDirectory(DataRoot);
        File.WriteAllText(TokensFile, $"{{\"{TestClientId}\": \"{TestTokenHash}\"}}");

        SetEnv("WORKPULSE_DATA_ROOT", DataRoot);
        SetEnv("WORKPULSE_TOKENS_FILE", TokensFile);
        SetEnv(AdminAuthService.EnvVarName, TestAdminPasswordHash);
        // Jangan ikat UDP discovery 5198 / jalankan sweep retensi di tes:
        // fixture pertama yang jalan merebut port itu dan pengumuman LAN
        // asli bisa masuk DB fixture (hasil bergantung urutan class).
        SetEnv("WORKPULSE_DISCOVERY_ENABLED", "false");
        SetEnv("WORKPULSE_RETENTION_ENABLED", "false");

        // Build WebApplication secara manual untuk menghindari masalah WebApplicationFactory
        // dengan top-level statements dan konfigurasi yang tidak dilempar dengan benar.
        var builder = WebApplication.CreateBuilder(new[] { "--urls", "http://127.0.0.1:0" });
        builder.Configuration["WorkPulse:DataRoot"] = DataRoot;
        builder.Configuration["WorkPulse:TokensFile"] = TokensFile;
        AppBuilder.ConfigureServices(builder, DataRoot, TokensFile);
        // Registrasi terakhir menang untuk resolusi tunggal: PairingStore
        // memakai jam tetap fixture, bukan TimeProvider.System.
        builder.Services.AddSingleton<TimeProvider>(new FixedTimeProvider(PairingNow));
        var app = builder.Build();
        _app = app;
        // Urutan sama seperti Program.cs: exception handler dulu, lalu
        // header keamanan + anti-cache, lalu auth, lalu file statis,
        // lalu endpoint.
        AppBuilder.UseGlobalExceptionHandler(app);
        AppBuilder.UseSecurityHeaders(app);
        AppBuilder.UseNoStoreCacheHeaders(app);
        AppBuilder.UseAdminAuth(app);
        AppBuilder.UseClientRateLimit(app);
        app.UseDefaultFiles();
        app.UseStaticFiles();
        var sqlite = app.Services.GetRequiredService<WorkPulse.Server.Storage.SqliteStorage>();
        SqliteStorage = sqlite;
        ServerTime = app.Services.GetRequiredService<IServerTime>();
        sqlite.RebuildFromJsonl(DataRoot);
        AppBuilder.MapEndpoints(app);
        app.Start();
        var server = app.Services.GetRequiredService<IServer>();
        var addresses = server.Features.Get<IServerAddressesFeature>();
        var address = addresses?.Addresses.FirstOrDefault() ?? "http://127.0.0.1:0";
        HttpClient = new HttpClient { BaseAddress = new Uri(address) };
        HttpClient.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", TestToken);
        AnonymousHttpClient = new HttpClient { BaseAddress = new Uri(address) };

        // Login sebagai admin supaya HttpClient (yang dipakai tes lama untuk
        // /clients, /latest, /timeline) membawa cookie sesi yang valid.
        // HttpClient tidak menyimpan cookie sendiri, jadi tempel manual.
        using var loginClient = new HttpClient { BaseAddress = new Uri(address) };
        var loginResp = await loginClient.PostAsJsonAsync("/login", new { password = TestAdminPassword });
        loginResp.EnsureSuccessStatusCode();
        var setCookie = loginResp.Headers.GetValues("Set-Cookie").First();
        HttpClient.DefaultRequestHeaders.Add("Cookie", setCookie.Split(';')[0]);
        // CSRF (H-D2): POST state-changing wajib membawa X-CSRF-Token yang
        // cocok dengan sesi — tempel token dari respons login di sini supaya
        // tes lama yang POST /rules, /rename, /config tetap lolos.
        var loginBody = await loginResp.Content.ReadAsStringAsync();
        using var loginDoc = System.Text.Json.JsonDocument.Parse(loginBody);
        TestCsrfToken = loginDoc.RootElement.GetProperty("csrfToken").GetString() ?? string.Empty;
        HttpClient.DefaultRequestHeaders.Add("X-CSRF-Token", TestCsrfToken);
    }

    private void SetEnv(string name, string value)
    {
        _envBefore.TryAdd(name, Environment.GetEnvironmentVariable(name));
        Environment.SetEnvironmentVariable(name, value);
    }

    public async Task DisposeAsync()
    {
        HttpClient?.Dispose();
        AnonymousHttpClient?.Dispose();
        if (_app is not null)
        {
            // Stop + dispose app: tanpa ini hosted service dan file DB
            // fixture bocor (terkunci di Windows) dan menumpuk per class.
            try { await _app.StopAsync(); } catch { }
            try { await _app.DisposeAsync(); } catch { }
            _app = null;
        }
        foreach (var (name, value) in _envBefore)
            Environment.SetEnvironmentVariable(name, value);
        try { Directory.Delete(DataRoot, true); } catch { }
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
