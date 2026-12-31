using Microsoft.AspNetCore.Diagnostics;
using Microsoft.Extensions.Logging;
using WorkPulse.Server.Auth;
using WorkPulse.Server.Endpoints;
using WorkPulse.Server.Services;
using WorkPulse.Server.Storage;

var builder = WebApplication.CreateBuilder(args);

// Konfigurasi dari appsettings + env override
var dataRoot = builder.Configuration["WorkPulse:DataRoot"] ?? Environment.GetEnvironmentVariable("WORKPULSE_DATA_ROOT") ?? "./data";
var tokensFile = builder.Configuration["WorkPulse:TokensFile"] ?? Environment.GetEnvironmentVariable("WORKPULSE_TOKENS_FILE") ?? Path.Combine(dataRoot, "tokens.json");

// Folder data + tokens dibuat server sendiri bila belum ada (tidak ada
// lagi mkdir/touch manual di instalasi); di Docker, entrypoint.sh
// menyiapkan kepemilikan folder bind-mount sebelum drop ke user workpulse.
AppBuilder.EnsureDataDirectories(dataRoot, tokensFile);

AppBuilder.ConfigureServices(builder, dataRoot, tokensFile);

var app = builder.Build();

// Reset Admin utama (Tugas C): reset dari ADMIN_RESET_PASSWORD, lalu
// pastikan selalu ada satu Admin utama. Sesudah Build (butuh DI) dan
// sebelum Run. Kata sandi TIDAK PERNAH masuk log — lihat helper.
// Tidak ada lagi seed akun "admin": akun admin pertama dibuat lewat
// POST /login/setup (form setup di web) saat instalasi baru.
AppBuilder.EnsureMainAdminOnStartup(app);

// Jaring pengaman global (T3) — PALING AWAL supaya menangkap exception
// dari middleware/endpoint mana pun.
AppBuilder.UseGlobalExceptionHandler(app);

// Header keamanan (H-D2/M-D9) di SEMUA respons, termasuk 401/302.
AppBuilder.UseSecurityHeaders(app);

// Header anti-cache dokumen + API (fix8-C): no-store supaya tombol kembali
// setelah logout tidak menampilkan dashboard lama dari cache/bfcache.
// SEBELUM auth + file statis agar diterapkan ke SEMUA respons (401/302
// middleware, halaman, JSON API) — bukan hanya file statis.
AppBuilder.UseNoStoreCacheHeaders(app);

// Auth admin HARUS sebelum file statis: kalau tidak, wwwroot (index.html,
// app.js, ...) lolos tanpa login. Middleware melindungi semua route + file
// statis kecuali /health, /login(+POST), /login.html, dan endpoint client
// Bearer (/ingest, POST /live, GET .../config) — lihat AdminAuthMiddleware.
AppBuilder.UseAdminAuth(app);

// Rate limit ingest/live (M-S5, Fase 2.2): setelah auth admin (yang
// membebaskan jalur client), sebelum endpoint.
AppBuilder.UseClientRateLimit(app);

// Dashboard web (wwwroot): disajikan di / - API tetap di /health, /clients, dst.
app.UseDefaultFiles();
app.UseStaticFiles();

// Rebuild SQLite read-model dari JSONL saat startup (JSONL adalah sumber kebenaran)
// H-S2: rebuild yang gagal total (di luar baris beracun yang sudah dilewati
// per baris di SqliteStorage) tidak boleh crash-loop server saat start —
// catat dan lanjut dengan data yang sudah termuat.
var sqlite = app.Services.GetRequiredService<SqliteStorage>();
try
{
    sqlite.RebuildFromJsonl(dataRoot);
}
catch (Exception ex)
{
    app.Logger.LogError(ex, "RebuildFromJsonl gagal; server tetap berjalan dengan data yang ada");
}

AppBuilder.MapEndpoints(app);

app.Run();

public static class AppBuilder
{
    public static void ConfigureServices(WebApplicationBuilder builder, string dataRoot, string tokensFile)
    {
        // AdminAuthService sebagai singleton. Hash legacy di env bersifat
        // opsional — tanpa hash, login legacy tidak tersedia dan server
        // tetap start (lihat AdminAuthService).
        builder.Services.AddSingleton(new AdminAuthService());

        // H-D2: flag Secure cookie sesi — default MATI. Hanya true bila
        // aplikasi dikonfigurasi untuk HTTPS/TLS (M-O2); di HTTP polos
        // cookie Secure tidak pernah dikirim browser. Konfigurasi:
        // WorkPulse:CookieSecure (appsettings) atau WORKPULSE_COOKIE_SECURE.
        var cookieSecure = false;
        if (bool.TryParse(builder.Configuration["WorkPulse:CookieSecure"], out var configuredSecure))
        {
            cookieSecure = configuredSecure;
        }
        else if (bool.TryParse(Environment.GetEnvironmentVariable("WORKPULSE_COOKIE_SECURE"), out var envSecure))
        {
            cookieSecure = envSecure;
        }
        builder.Services.AddSingleton(new AdminCookieOptions(cookieSecure));
        builder.Services.AddSingleton<LoginEndpoints>();
        builder.Services.AddSingleton<TokenStore>(sp =>
            new TokenStore(tokensFile, sp.GetService<ILogger<TokenStore>>()));
        builder.Services.AddSingleton<ClientRateLimiter>();
        builder.Services.AddSingleton<AdminAccountService>(sp =>
            new AdminAccountService(sp.GetRequiredService<SqliteStorage>()));
        builder.Services.AddSingleton<AdminEndpoints>();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<PairingStore>(sp =>
            new PairingStore(sp.GetRequiredService<TimeProvider>(),
                sp.GetService<ILogger<PairingStore>>()));
        builder.Services.AddSingleton<PairingVerifyRateLimiter>();
        builder.Services.AddSingleton<PairingVerifyRateLimiter>();
        builder.Services.AddSingleton<PairingNameStore>(sp =>
            new PairingNameStore(Path.Combine(dataRoot, "pairing-names.json"), sp.GetService<ILogger<PairingNameStore>>()));
        builder.Services.AddSingleton<PairingEndpoints>();
        builder.Services.AddSingleton<UpdateManifestStore>(sp =>
            new UpdateManifestStore(Path.Combine(dataRoot, "updates"), sp.GetService<ILogger<UpdateManifestStore>>()));
        builder.Services.AddSingleton<AgentUpdateUploadService>(sp =>
            new AgentUpdateUploadService(
                Path.Combine(dataRoot, "updates"),
                sp.GetRequiredService<UpdateManifestStore>(),
                sp.GetService<ILogger<AgentUpdateUploadService>>()));
        // Versi yang sedang jalan (dari ENV build-arg image) + checker
        // GHCR untuk Check-for-updates server (klik admin saja).
        builder.Services.AddSingleton<RunningVersion>(sp => new RunningVersion());
        builder.Services.AddSingleton<GhcrUpdateChecker>(sp =>
            new GhcrUpdateChecker(
                new HttpClient { Timeout = TimeSpan.FromSeconds(15) },
                sp.GetRequiredService<RunningVersion>(),
                sp.GetService<ILogger<GhcrUpdateChecker>>()));
        builder.Services.AddSingleton<UpdateEndpoints>();
        builder.Services.AddSingleton<JsonlStorage>(sp => new JsonlStorage(dataRoot, sp.GetService<ILogger<JsonlStorage>>()));
        // Fase 5.1: daftar pengecualian (default ter-embed + override
        // <dataRoot>/exclusions.json, dibaca ulang tanpa restart).
        builder.Services.AddSingleton(sp => new ExclusionListProvider(dataRoot, sp.GetService<ILogger<ExclusionListProvider>>()));
        builder.Services.AddSingleton<SqliteStorage>(sp => new SqliteStorage(
            Path.Combine(dataRoot, "workpulse.db"),
            sp.GetService<ILogger<SqliteStorage>>()));
        // Waktu server: zona efektif = override dashboard (timezone.json)
        // atau zona lokal sistem; menggantikan JakartaTime (hardcode WIB).
        builder.Services.AddSingleton<IServerTime>(sp => new ServerTime(
            Path.Combine(dataRoot, "timezone.json"),
            sp.GetService<ILogger<ServerTime>>()));
        builder.Services.AddSingleton<TimeEndpoints>();
        builder.Services.AddSingleton<LockManager>();
        builder.Services.AddSingleton<ReadEndpoints>();
        builder.Services.AddSingleton<IngestEndpoint>();
        builder.Services.AddSingleton<LiveStateStore>();
        builder.Services.AddSingleton<LiveEndpoints>();
        builder.Services.AddSingleton<RulesEndpoints>();
        builder.Services.AddSingleton<SettingsEndpoints>();
        builder.Services.AddSingleton<RenameEndpoints>();

        // Discovery LAN: port + aktif/tidak dari env var (default 5198 / aktif).
        var discoveryPort = 5198;
        if (int.TryParse(Environment.GetEnvironmentVariable("WORKPULSE_DISCOVERY_PORT"), out var configuredPort)
            && configuredPort is >= 1 and <= 65535)
        {
            discoveryPort = configuredPort;
        }
        var discoveryEnabled = true;
        if (bool.TryParse(Environment.GetEnvironmentVariable("WORKPULSE_DISCOVERY_ENABLED"), out var configuredEnabled))
        {
            discoveryEnabled = configuredEnabled;
        }
        builder.Services.AddSingleton(new DiscoveryOptions(discoveryPort, discoveryEnabled));
        builder.Services.AddHostedService<DiscoveryListener>();

        // Retensi otomatis (90 hari).
        // WORKPULSE_RETENTION_DAYS menimpa default (harus >= 1, kalau
        // tidak pakai 90); WORKPULSE_RETENTION_ENABLED=false mematikan
        // sweep. Service jalan sekali saat startup lalu tiap 24 jam.
        var retentionDays = RetentionService.DefaultRetentionDays;
        if (int.TryParse(Environment.GetEnvironmentVariable("WORKPULSE_RETENTION_DAYS"), out var configuredDays)
            && configuredDays >= 1)
        {
            retentionDays = configuredDays;
        }
        var retentionEnabled = true;
        if (bool.TryParse(Environment.GetEnvironmentVariable("WORKPULSE_RETENTION_ENABLED"), out var configuredRetentionEnabled))
        {
            retentionEnabled = configuredRetentionEnabled;
        }
        builder.Services.AddSingleton(new RetentionOptions(retentionDays, retentionEnabled));
        builder.Services.AddHostedService<RetentionService>();
    }

    /// <summary>
    /// Buat folder data + tokens dan file tokens.json kosong bila belum ada
    /// (instalasi baru): tidak ada lagi langkah mkdir/touch manual.
    /// tokens.json kosong berisi "{}" (map token kosong) supaya TokenStore
    /// bisa langsung membacanya. File yang sudah ada TIDAK ditimpa.
    /// Dipanggil dari Program.cs sebelum ConfigureServices, dan dipakai tes.
    /// </summary>
    public static void EnsureDataDirectories(string dataRoot, string tokensFile)
    {
        Directory.CreateDirectory(dataRoot);
        var tokensDir = Path.GetDirectoryName(tokensFile);
        if (!string.IsNullOrWhiteSpace(tokensDir))
        {
            Directory.CreateDirectory(tokensDir);
        }

        if (!File.Exists(tokensFile))
        {
            File.WriteAllText(tokensFile, "{}");
        }
    }

    /// <summary>
    /// Reset + pastikan Admin utama saat startup (Tugas C), dipanggil sekali
    /// dari Program.cs sesudah Build, sebelum Run — dan dipakai tes startup
    /// tanpa menjalankan server. Urutan: (1) reset bila ADMIN_RESET_PASSWORD
    /// diset dan Admin utama ada; (2) EnsureMainAdmin menunjuk akun "admin"
    /// bila ada dan belum ada Admin utama; bila tidak ada akun "admin",
    /// tidak menunjuk siapa pun (akun lain tidak pernah diangkat diam-diam).
    /// Kata sandi TIDAK PERNAH masuk log — hanya statusnya.
    /// </summary>
    public static void EnsureMainAdminOnStartup(WebApplication app)
    {
        var accounts = app.Services.GetRequiredService<AdminAccountService>();
        var logger = app.Logger;

        var reset = Environment.GetEnvironmentVariable(AdminAccountService.ResetPasswordEnvVar);
        if (!string.IsNullOrWhiteSpace(reset) && accounts.GetMainAdmin() is not null)
        {
            accounts.ResetMainAdminPassword(reset);
            logger.LogWarning("ADMIN_RESET_PASSWORD sedang diset: kata sandi Admin utama direset — hapus env var ini sesudah restart");
        }

        var main = accounts.EnsureMainAdmin();
        if (main is not null)
        {
            logger.LogInformation("Admin utama: {Username}", main.Username);
        }
    }

    /// <summary>
    /// Jaring pengaman global (T3): exception yang lolos dari endpoint mana
    /// pun dijawab 500 generik + correlation_id, dan dicatat server-side.
    /// </summary>
    public static void UseGlobalExceptionHandler(WebApplication app)
    {
        app.UseExceptionHandler(errorApp => errorApp.Run(async context =>
        {
            var feature = context.Features.Get<IExceptionHandlerFeature>();
            var logger = context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("WorkPulse.Server");
            logger?.LogError(feature?.Error, "Unhandled exception {TraceId}", context.TraceIdentifier);
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsJsonAsync(new
            {
                error = "Internal server error",
                correlation_id = context.TraceIdentifier
            });
        }));
    }

    /// <summary>
    /// H-D2/M-D9: header keamanan di SEMUA respons — CSP + X-Frame-Options.
    /// login.html memakai CSS+JS inline dan dashboard memakai skrip lokal,
    /// jadi script/style 'unsafe-inline' diperlukan sampai inline itu
    /// dipindah ke file. frame-ancestors 'none' + X-Frame-Options DENY
    /// melarang dashboard di-iframe (clickjacking).
    /// </summary>
    public static void UseSecurityHeaders(WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            context.Response.Headers["Content-Security-Policy"] =
                "default-src 'self'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; connect-src 'self'; font-src 'self'; object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'";
            context.Response.Headers["X-Frame-Options"] = "DENY";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            await next();
        });
    }

    /// <summary>
    /// Header anti-cache untuk dokumen + respons API (fix8-C — celah logout:
    /// tanpa ini, tombol kembali setelah logout bisa menampilkan salinan
    /// dashboard dari cache browser/bfcache sesaat).
    ///
    /// Dipasang sebagai middleware sendiri, SEBELUM auth + file statis, dan
    /// BUKAN sebagai OnPrepareResponse di UseStaticFiles — alasannya:
    /// OnPrepareResponse hanya menjangkau file statis, sementara yang
    /// sensitif juga mencakup respons JSON API (/clients, /rules, ...),
    /// redirect 302 ke /login, dan 401 dari middleware auth. Middleware
    /// di posisi ini menambahkan header sebelum next() sehingga bertahan
    /// di respons apa pun yang dihasilkan di hilir (file statis maupun
    /// endpoint tidak pernah menimpa Cache-Control).
    ///
    /// Yang DIBERI no-store: semua path KECUALI aset statis berekstensi
    /// (.js/.css/.webp/.png/...). Aset dikecualikan dengan sadar: bfcache
    /// hanya menyimpan dokumen (bukan subresource), aset tidak membawa
    /// data sensitif, dan tidak ada caching aset yang disengaja untuk
    /// dirusak (tidak ada max-age/OnPrepareResponse di mana pun — grep
    /// Cache-Control di server C# kosong sebelum perubahan ini); memberi
    /// no-store pada webp 3200 (1,5 MB)
    /// hanya memaksa unduh ulang tiap navigasi tanpa keuntungan keamanan.
    /// Halaman publik (/login, /login.html, /health) ikut no-store:
    /// tidak merugikan, dan menutup celah yang sama di halaman login.
    /// </summary>
    public static void UseNoStoreCacheHeaders(WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            if (!IsCacheableAssetPath(context.Request.Path.Value))
            {
                context.Response.Headers.CacheControl = "no-store";
                context.Response.Headers.Pragma = "no-cache";
                context.Response.Headers.Expires = "0";
            }
            await next();
        });
    }

    /// <summary>True bila path adalah aset statis berekstensi (JS/CSS/
    /// gambar/font/source-map) — kelompok yang TIDAK diberi no-store.</summary>
    private static bool IsCacheableAssetPath(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return false;
        }
        var ext = Path.GetExtension(path);
        return ext.Equals(".js", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".css", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".webp", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".gif", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".svg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".ico", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".woff", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".woff2", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".ttf", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".map", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Pasang middleware auth admin. Dipanggil SEBELUM UseStaticFiles
    /// (Program.cs) dan SEBELUM MapEndpoints (tes memakai jalur yang sama).</summary>
    public static void UseAdminAuth(WebApplication app)
    {
        app.UseMiddleware<AdminAuthMiddleware>();
    }

    /// <summary>Pasang rate limit ingest/live (M-S5, Fase 2.2). Dipanggil
    /// SETELAH UseAdminAuth (yang membebaskan /ingest + POST /live dari
    /// cookie admin) dan SEBELUM MapEndpoints. Tes memakai jalur yang sama
    /// — TestFixture harus memanggil ini juga.</summary>
    public static void UseClientRateLimit(WebApplication app)
    {
        app.UseMiddleware<ClientRateLimitMiddleware>();
    }

    public static void MapEndpoints(WebApplication app)
    {
        // Login admin: GET /login redirect ke /login.html, POST /login set cookie sesi.
        app.MapGet("/login", () => app.Services.GetRequiredService<LoginEndpoints>().GetLogin());

        app.MapPost("/login", async (
            HttpRequest request,
            LoginEndpoints endpoints,
            CancellationToken ct) => await endpoints.HandleLoginAsync(request, ct));

        // GET /login/first-login: publik, tanpa sesi — halaman login
        // membaca dari sini apakah server belum punya akun admin
        // ({ needs_setup: true } = tampilkan form setup akun pertama).
        app.MapGet("/login/first-login", () =>
            app.Services.GetRequiredService<LoginEndpoints>().HandleFirstLogin());

        // POST /login/setup: publik, tanpa sesi — buat akun admin pertama
        // (hanya bila belum ada akun sama sekali; bila sudah ada → 409).
        app.MapPost("/login/setup", async (
            HttpRequest request,
            LoginEndpoints endpoints,
            CancellationToken ct) => await endpoints.HandleSetupAsync(request, ct));

        // Logout admin: cabut sesi di sisi server (H-D2). Dijaga CSRF oleh
        // middleware — butuh cookie sesi + header X-CSRF-Token.
        app.MapPost("/logout", (HttpRequest request) =>
            app.Services.GetRequiredService<LoginEndpoints>().HandleLogout(request));

        // GET /csrf: token CSRF sesi saat ini untuk dashboard (H-D2 wiring).
        // Dashboard memuatnya saat start supaya tidak bergantung pada
        // login.html; tanpa cookie sesi valid → 401 JSON (middleware).
        app.MapGet("/csrf", (HttpRequest request) =>
            app.Services.GetRequiredService<LoginEndpoints>().HandleGetCsrf(request));

        app.MapPost("/ingest/{clientId}/{artifactType}/{date}", async (
            string clientId,
            string artifactType,
            string date,
            HttpRequest request,
            IngestEndpoint endpoint,
            CancellationToken ct) => await endpoint.HandleAsync(clientId, artifactType, date, request, ct));

        // Live state (ephemeral, memori saja) + config interval live (SQLite).
        app.MapPost("/live/{clientId}", async (
            string clientId,
            HttpRequest request,
            LiveEndpoints endpoints,
            CancellationToken ct) => await endpoints.HandleLivePostAsync(clientId, request, ct));

        app.MapGet("/clients/{clientId}/live", (string clientId) =>
            app.Services.GetRequiredService<LiveEndpoints>().GetLive(clientId));

        app.MapGet("/clients/{clientId}/config", (string clientId, HttpRequest request) =>
            app.Services.GetRequiredService<LiveEndpoints>().GetConfig(clientId, request));

        app.MapPost("/clients/{clientId}/config", async (
            string clientId,
            HttpRequest request,
            LiveEndpoints endpoints,
            CancellationToken ct) => await endpoints.SetClientConfigAsync(clientId, request, ct));

        app.MapPost("/config", async (
            HttpRequest request,
            LiveEndpoints endpoints,
            CancellationToken ct) => await endpoints.SetGlobalConfigAsync(request, ct));

        app.MapGet("/health", () => app.Services.GetRequiredService<ReadEndpoints>().Health());

        // Aturan produktivitas (SQLite, di-seed default v1) + inventaris aplikasi.
        app.MapGet("/rules", () => app.Services.GetRequiredService<RulesEndpoints>().GetRules());

        app.MapPost("/rules", async (HttpRequest request) =>
            await app.Services.GetRequiredService<RulesEndpoints>().PostRules(request));

        app.MapGet("/inventory", () => app.Services.GetRequiredService<RulesEndpoints>().GetInventory());

        // Ganti nama tampilan (alias) client — di balik middleware login admin
        // (path diawali /clients -> tanpa cookie 401 JSON, seperti /rules).
        app.MapPost("/clients/{clientId}/rename", async (
            string clientId,
            HttpRequest request,
            RenameEndpoints endpoints) => await endpoints.RenameAsync(clientId, request));

        app.MapGet("/clients", () => app.Services.GetRequiredService<ReadEndpoints>().GetClients());

        // PC & Agent: daftar + detail per client (di balik middleware login
        // admin seperti /clients — path diawali /clients).
        app.MapGet("/clients/agents", () => app.Services.GetRequiredService<ReadEndpoints>().GetAgents());

        app.MapGet("/clients/{clientId}/agent", (string clientId) =>
            app.Services.GetRequiredService<ReadEndpoints>().GetAgent(clientId));

        app.MapGet("/clients/discovered", () => app.Services.GetRequiredService<ReadEndpoints>().GetDiscovered());

        app.MapGet("/clients/{client_id}/latest", (string client_id) =>
            app.Services.GetRequiredService<ReadEndpoints>().GetLatest(client_id));

        app.MapGet("/clients/{client_id}/timeline", (string client_id, string? date) =>
            app.Services.GetRequiredService<ReadEndpoints>().GetTimeline(client_id, date));

        // Admin: akun (Fase 2.3/2.9) + token pendaftaran (M-O7, Fase 2.4).
        // Semua di balik middleware sesi admin + CSRF (AdminAuthMiddleware).
        app.MapGet("/admin/accounts", () =>
            app.Services.GetRequiredService<AdminEndpoints>().ListAccounts());

        app.MapPost("/admin/accounts", async (
            HttpRequest request,
            AdminEndpoints endpoints,
            CancellationToken ct) => await endpoints.CreateAccountAsync(request, ct));

        app.MapPost("/admin/account/change-password", async (
            HttpRequest request,
            AdminEndpoints endpoints,
            CancellationToken ct) => await endpoints.ChangePasswordAsync(request, ct));

        app.MapPost("/admin/accounts/delete", async (
            HttpRequest request,
            AdminEndpoints endpoints,
            CancellationToken ct) => await endpoints.DeleteAccountAsync(request, ct));

        app.MapPost("/admin/accounts/rename", async (
            HttpRequest request,
            AdminEndpoints endpoints,
            CancellationToken ct) => await endpoints.RenameAccountAsync(request, ct));

        app.MapPost("/admin/accounts/reset-password", async (
            HttpRequest request,
            AdminEndpoints endpoints,
            CancellationToken ct) => await endpoints.ResetPasswordAsync(request, ct));

        // Tunjuk Admin utama baru (Tugas B): hanya Admin utama saat ini
        // yang boleh memanggil (dicek di handler, bukan middleware).
        app.MapPost("/admin/accounts/set-main", async (
            HttpRequest request,
            AdminEndpoints endpoints,
            CancellationToken ct) => await endpoints.SetMainAdminAsync(request, ct));

        // Settings: identitas sesi,
        // Catatan perubahan, meta retensi, ekspor CSV, rekam cetak.
        // Semua di balik middleware sesi admin + CSRF (AdminAuthMiddleware).
        app.MapGet("/admin/me", (HttpRequest request) =>
            app.Services.GetRequiredService<SettingsEndpoints>().GetMe(request));

        app.MapGet("/admin/audit", () =>
            app.Services.GetRequiredService<SettingsEndpoints>().GetAudit());

        app.MapGet("/admin/settings-meta", () =>
            app.Services.GetRequiredService<SettingsEndpoints>().GetSettingsMeta());

        app.MapGet("/admin/export.csv", (HttpRequest request) =>
            app.Services.GetRequiredService<SettingsEndpoints>().ExportCsv(request));

        app.MapPost("/admin/record-print", (HttpRequest request) =>
            app.Services.GetRequiredService<SettingsEndpoints>().RecordPrint(request));

        app.MapPost("/admin/record-csv", (HttpRequest request) =>
            app.Services.GetRequiredService<SettingsEndpoints>().RecordCsv(request));

        app.MapGet("/admin/tokens", () =>
            app.Services.GetRequiredService<AdminEndpoints>().ListTokens());

        app.MapPost("/admin/tokens/rotate", async (
            HttpRequest request,
            AdminEndpoints endpoints,
            CancellationToken ct) => await endpoints.RotateTokenAsync(request, ct));

        app.MapPost("/admin/tokens/issue", async (
            HttpRequest request,
            AdminEndpoints endpoints,
            CancellationToken ct) => await endpoints.IssueTokenAsync(request, ct));

        app.MapPost("/admin/tokens/revoke", async (
            HttpRequest request,
            AdminEndpoints endpoints,
            CancellationToken ct) => await endpoints.RevokeTokenAsync(request, ct));

        app.MapPost("/admin/tokens/reload", () =>
            app.Services.GetRequiredService<AdminEndpoints>().ReloadTokens());

        // Hapus koneksi/registrasi satu PC: nama wajib
        // sama persis dengan yang tampil di Daftar PC (case sensitive).
        // Di balik middleware sesi admin + CSRF (AdminAuthMiddleware).
        app.MapPost("/admin/clients/delete", async (
            HttpRequest request,
            AdminEndpoints endpoints,
            CancellationToken ct) => await endpoints.DeleteClientAsync(request, ct));

        // Enrollment PC kode pairing 6 digit (slice 2): issue/list/current/
        // close di balik sesi admin + CSRF (middleware); verify publik
        // (dibebaskan di AdminAuthMiddleware, tanpa sesi admin).
        app.MapPost("/admin/pairing/issue", async (
            HttpRequest request,
            PairingEndpoints endpoints,
            CancellationToken ct) => await endpoints.IssuePairingAsync(request, ct));

        app.MapGet("/admin/pairing", () =>
            app.Services.GetRequiredService<PairingEndpoints>().ListPairing());

        app.MapGet("/admin/pairing/{pcName}", (string pcName) =>
            app.Services.GetRequiredService<PairingEndpoints>().GetCurrentPairing(pcName));

        app.MapPost("/admin/pairing/close", async (
            HttpRequest request,
            PairingEndpoints endpoints,
            CancellationToken ct) => await endpoints.ClosePairingAsync(request, ct));

        app.MapPost("/pairing/verify", async (
            HttpRequest request,
            PairingEndpoints endpoints,
            CancellationToken ct) => await endpoints.VerifyPairingAsync(request, ct));

        // Update Agent dari server (Fase 3.3): manifest + paket di balik
        // Bearer client (dibebaskan dari cookie admin oleh
        // AdminAuthMiddleware, seperti /ingest dan POST /live); reload
        // di balik sesi admin + CSRF (middleware).
        app.MapGet("/client/updates/manifest", (HttpRequest request) =>
            app.Services.GetRequiredService<UpdateEndpoints>().GetManifest(request));

        app.MapGet("/client/updates/package/{version}", (string version, HttpRequest request) =>
            app.Services.GetRequiredService<UpdateEndpoints>().GetPackage(version, request));

        app.MapPost("/admin/updates/reload", () =>
            app.Services.GetRequiredService<UpdateEndpoints>().ReloadManifest());

        // Upload paket Agent lewat dashboard (rilis v1.0.0, Agent saja):
        // Unggah -> Verifikasi -> Update Now; rollback ke versi lama.
        // Semua di balik sesi admin + CSRF (middleware).
        app.MapPost("/admin/updates/upload", async (
            HttpRequest request,
            UpdateEndpoints endpoints,
            CancellationToken ct) => await endpoints.UploadAsync(request, ct));

        app.MapPost("/admin/updates/verify", async (
            HttpRequest request,
            UpdateEndpoints endpoints,
            CancellationToken ct) => await endpoints.VerifyAsync(request, ct));

        app.MapPost("/admin/updates/publish", async (
            HttpRequest request,
            UpdateEndpoints endpoints,
            CancellationToken ct) => await endpoints.PublishAsync(request, ct));

        app.MapPost("/admin/updates/rollback", async (
            HttpRequest request,
            UpdateEndpoints endpoints,
            CancellationToken ct) => await endpoints.RollbackAsync(request, ct));

        app.MapGet("/admin/updates/staged/{version}", (string version) =>
            app.Services.GetRequiredService<UpdateEndpoints>().GetStaged(version));

        app.MapGet("/admin/updates/published", () =>
            app.Services.GetRequiredService<UpdateEndpoints>().ListPublished());

        // Check-for-updates server via GHCR (klik admin saja; Pengaturan).
        app.MapGet("/admin/updates/check-server", async (
            UpdateEndpoints endpoints,
            CancellationToken ct) => await endpoints.CheckServerAsync(ct));

        // Zona waktu server: GET zona aktif + jam server, POST ubah override
        // (admin + CSRF via middleware, seperti endpoint /admin/... lain).
        app.MapGet("/admin/timezone", () =>
            app.Services.GetRequiredService<TimeEndpoints>().GetTimezone());

        app.MapPost("/admin/timezone", async (HttpRequest request) =>
            await app.Services.GetRequiredService<TimeEndpoints>().SetTimezoneAsync(request));

        // Ambang selisih jam (TimeSync): POST ubah threshold (admin + CSRF
        // via middleware, seperti endpoint /admin/... lain).
        app.MapPost("/admin/clock-threshold", async (HttpRequest request) =>
            await app.Services.GetRequiredService<TimeEndpoints>().SetClockThresholdAsync(request));
    }
}
