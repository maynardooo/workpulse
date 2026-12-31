using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace WorkPulse.Server.Auth;

/// <summary>
/// Login admin tunggal untuk dashboard (item 5) — jalur LEGACY via hash env.
/// (Fase 2.3: akun DB ber-salt tinggal di AdminAccountService; LoginEndpoints
/// memilih jalur akun bila body membawa username, jalur ini bila tidak.)
///
/// - Kata sandi admin TIDAK disimpan: server hanya membaca SHA256-hex dari
///   env var WORKPULSE_ADMIN_PASSWORD_HASH dan membandingkannya dengan
///   FixedTimeEquals, mengikuti pola TokenStore.
/// - Sesi: token acak 32 byte (hex), disimpan in-memory saja, berlaku 7 hari.
///   Cookie HttpOnly "wp_admin_session". Restart server = semua sesi hangus.
///   Sesi membawa nama akun DB yang login (null = legacy, lihat CreateSession).
/// - Tiap sesi membawa token CSRF acak (32 byte hex) yang dikembalikan POST
///   /login; POST state-changing wajib mengirimnya di header X-CSRF-Token
///   (H-D2). Sesi dapat dicabut via RevokeSession (POST /logout).
/// - Rate limit login: 5 kegagalan per IP per 15 menit, lalu kunci sementara
///   (429) — mengikuti pola archive (5 failures per IP per 15 min).
/// - Hash env BERSIFAT OPSIONAL (back-compat install lama): bila env var
///   WORKPULSE_ADMIN_PASSWORD_HASH diset dengan SHA256-hex 64 karakter yang
///   valid, login legacy via hash itu tetap jalan. Bila tidak diset / tidak
///   valid, login legacy TIDAK tersedia (VerifyPassword selalu false) dan
///   server tetap start — login hanya lewat akun DB. Tidak ada lagi
///   fail-closed saat startup.
/// </summary>
public sealed class AdminAuthService
{
    public const string EnvVarName = "WORKPULSE_ADMIN_PASSWORD_HASH";
    public const string CookieName = "wp_admin_session";
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(7);
    public const int MaxFailures = 5;
    public static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(15);

    /// <summary>Hash SHA-256 hex kata sandi legacy, atau null bila login
    /// legacy tidak dikonfigurasi (env var tidak diset / tidak valid).
    /// Tanpa hash, server tetap start dan login legacy tidak tersedia.</summary>
    private readonly string? _passwordHashHex;

    /// <summary>True bila login legacy tersedia (hash env valid diset).</summary>
    public bool HasLegacyPassword => _passwordHashHex is not null;

    private readonly ConcurrentDictionary<string, SessionRecord> _sessions = new(StringComparer.Ordinal);

    /// <summary>Satu sesi admin: kapan kedaluwarsa + token CSRF milik sesi itu.
    /// Username = akun DB yang login (null = login legacy via hash env,
    /// Fase 2.3: sesi tanpa username memakai kata sandi env lama).</summary>
    private sealed record SessionRecord(DateTimeOffset Expires, string CsrfToken, string? Username);
    private readonly ConcurrentDictionary<string, List<DateTimeOffset>> _failures = new(StringComparer.Ordinal);

    /// <summary>Baca hash dari env var. Hash yang kosong / tidak valid
    /// berarti login legacy tidak tersedia (bukan throw).</summary>
    public AdminAuthService()
        : this(Environment.GetEnvironmentVariable(EnvVarName))
    {
    }

    /// <summary>Konstruktor untuk tes: hash diberikan langsung. Hash yang
    /// kosong / tidak valid berarti login legacy tidak tersedia (bukan
    /// throw): server harus bisa start tanpa hash admin.</summary>
    internal AdminAuthService(string? passwordHashHex)
    {
        _passwordHashHex = IsValidHash(passwordHashHex)
            ? passwordHashHex!.ToLowerInvariant()
            : null;
    }

    private static bool IsValidHash(string? hash)
    {
        return !string.IsNullOrWhiteSpace(hash)
            && hash.Length == 64
            && hash.All(c => Uri.IsHexDigit(c));
    }

    /// <summary>SHA256-hex (huruf kecil) dari sebuah kata sandi. Dipakai tes untuk
    /// meng-generate hash dari password test di dalam tes itu sendiri.</summary>
    public static string HashPassword(string password)
    {
        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(password));
        return Convert.ToHexString(hashBytes).ToLowerInvariant();
    }

    /// <summary>Bandingkan kata sandi dengan hash yang disimpan (FixedTimeEquals, pola TokenStore).
    /// False bila login legacy tidak dikonfigurasi (tanpa hash).</summary>
    public bool VerifyPassword(string? password)
    {
        if (string.IsNullOrEmpty(password) || _passwordHashHex is null)
        {
            return false;
        }

        var candidateHex = HashPassword(password);
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(candidateHex),
            Encoding.UTF8.GetBytes(_passwordHashHex));
    }

    /// <summary>Buat sesi baru, kembalikan tokennya. Berlaku 7 hari.
    /// Token CSRF sesi dibuat di sini; ambil via TryGetCsrfToken.
    /// username = akun DB yang login (Fase 2.3); null = login legacy via
    /// hash env (tanpa nama akun).</summary>
    public string CreateSession(string? username = null)
    {
        var tokenBytes = RandomNumberGenerator.GetBytes(32);
        var token = Convert.ToHexString(tokenBytes).ToLowerInvariant();
        var csrfBytes = RandomNumberGenerator.GetBytes(32);
        var csrfToken = Convert.ToHexString(csrfBytes).ToLowerInvariant();
        _sessions[token] = new SessionRecord(DateTimeOffset.UtcNow.Add(SessionLifetime), csrfToken, username);
        return token;
    }

    /// <summary>Nama akun DB milik sesi ini (null = sesi legacy via hash env).
    /// False bila sesi tidak ada / sudah kedaluwarsa (lalu dibuang).</summary>
    public bool TryGetSessionUsername(string? sessionToken, out string? username)
    {
        username = null;
        if (string.IsNullOrEmpty(sessionToken))
        {
            return false;
        }
        if (!_sessions.TryGetValue(sessionToken, out var session))
        {
            return false;
        }
        if (session.Expires <= DateTimeOffset.UtcNow)
        {
            _sessions.TryRemove(sessionToken, out _);
            return false;
        }
        username = session.Username;
        return true;
    }

    /// <summary>Cabut SEMUA sesi milik satu identitas (dipakai ganti password,
    /// Fase 2.3: sesi lain akun itu ikut mati, pemiliknya harus login ulang).
    /// username null = cabut semua sesi legacy (login via hash env).</summary>
    public void RevokeSessionsForUser(string? username)
    {
        foreach (var (token, session) in _sessions)
        {
            if (string.Equals(session.Username, username, StringComparison.Ordinal))
            {
                _sessions.TryRemove(token, out _);
            }
        }
    }

    /// <summary>Token CSRF milik sesi ini (dikembalikan POST /login).
    /// False bila sesi tidak ada / sudah kedaluwarsa (lalu dibuang).</summary>
    public bool TryGetCsrfToken(string? sessionToken, out string? csrfToken)
    {
        csrfToken = null;
        if (string.IsNullOrEmpty(sessionToken))
        {
            return false;
        }
        if (!_sessions.TryGetValue(sessionToken, out var session))
        {
            return false;
        }
        if (session.Expires <= DateTimeOffset.UtcNow)
        {
            _sessions.TryRemove(sessionToken, out _);
            return false;
        }
        csrfToken = session.CsrfToken;
        return true;
    }

    /// <summary>Validasi header X-CSRF-Token terhadap token yang disimpan
    /// bersama sesi (FixedTimeEquals). False bila sesi/token hilang.</summary>
    public bool ValidateCsrfToken(string? sessionToken, string? csrfToken)
    {
        if (string.IsNullOrEmpty(csrfToken))
        {
            return false;
        }
        if (!TryGetCsrfToken(sessionToken, out var expected) || expected is null)
        {
            return false;
        }
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(csrfToken),
            Encoding.UTF8.GetBytes(expected));
    }

    /// <summary>Cabut satu sesi (logout / revokasi): cookie itu tidak lagi
    /// berlaku. True bila sesi memang ada dan terhapus.</summary>
    public bool RevokeSession(string? token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return false;
        }
        return _sessions.TryRemove(token, out _);
    }

    /// <summary>Validasi token sesi dari cookie. Sesi kedaluwarsa dibuang.</summary>
    public bool ValidateSession(string? token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return false;
        }

        if (!_sessions.TryGetValue(token, out var session))
        {
            return false;
        }

        if (session.Expires <= DateTimeOffset.UtcNow)
        {
            _sessions.TryRemove(token, out _);
            return false;
        }

        return true;
    }

    /// <summary>Apakah IP ini terkunci (sudah 5 gagal dalam 15 menit terakhir)?</summary>
    public bool IsLocked(string ip)
    {
        PruneFailures(ip);
        return _failures.TryGetValue(ip, out var list) && list.Count >= MaxFailures;
    }

    /// <summary>Sisa detik sampai kunci terbuka (untuk header Retry-After).</summary>
    public int LockedRetryAfterSeconds(string ip)
    {
        if (!_failures.TryGetValue(ip, out var list) || list.Count == 0)
        {
            return (int)FailureWindow.TotalSeconds;
        }

        var oldest = list.Min();
        var remaining = oldest.Add(FailureWindow) - DateTimeOffset.UtcNow;
        return Math.Max(1, (int)Math.Ceiling(remaining.TotalSeconds));
    }

    /// <summary>Catat satu kegagalan login dari IP ini.</summary>
    public void RecordFailure(string ip)
    {
        PruneFailures(ip);
        _failures.AddOrUpdate(ip,
            _ => new List<DateTimeOffset> { DateTimeOffset.UtcNow },
            (_, list) => { lock (list) { list.Add(DateTimeOffset.UtcNow); } return list; });
    }

    /// <summary>Hapus semua kegagalan IP ini (dipanggil saat login berhasil).</summary>
    public void ResetFailures(string ip) => _failures.TryRemove(ip, out _);

    private void PruneFailures(string ip)
    {
        if (!_failures.TryGetValue(ip, out var list))
        {
            return;
        }

        var cutoff = DateTimeOffset.UtcNow - FailureWindow;
        lock (list)
        {
            list.RemoveAll(t => t < cutoff);
        }
    }
}

/// <summary>
/// Middleware auth admin untuk SEMUA route + file statis, kecuali:
/// - /health (health check tetap terbuka),
/// - GET /login, POST /login, POST /login/setup (buat akun admin pertama),
///   dan GET /login.html (halaman login),
/// - endpoint client yang punya auth Bearer-nya sendiri via TokenStore
///   (POST /ingest/..., POST /live/..., GET /clients/{id}/config,
///   GET /client/updates/manifest, GET /client/updates/package/...) — ini
///   TIDAK boleh diblokir cookie admin, karena Service/Agent di PC client
///   tidak punya cookie admin; mereka sudah diautentikasi token client.
///   Keputusan sadar: memblokir /ingest akan mematikan seluruh monitoring.
///
/// Pencocokan path untuk pengecualian client adalah EKSKAK (Fase 2.1,
/// S-2/WP-AUTH-008): dulu GET path APA PUN yang berakhiran "/config"
/// lolos tanpa sesi; kini hanya GET /clients/{id}/config persis (3 segmen)
/// yang dibebaskan — GET /x/config, GET /config, dan sejenisnya wajib
/// sesi admin (401 JSON, karena path berakhiran /config dianggap API).
///
/// Tanpa cookie sesi yang valid:
/// - route API dashboard (/clients..., /config, /rules, /inventory, /csrf,
///   /logout, /admin...) → 401 JSON (kontrak untuk app.js: apiFetch mengarahkan ke
///   /login saat menerima 401),
/// - sisanya (/, file statis) → redirect 302 ke /login.
/// Dengan cookie valid, POST state-changing (/rules, /config,
/// /clients/{id}/rename, /clients/{id}/config, /logout, /admin/...) wajib membawa
/// header X-CSRF-Token yang cocok dengan token sesi (H-D2) — hilang/salah
/// → 403 JSON. POST /ingest dan POST /live tidak kena CSRF: mereka memakai
/// auth Bearer, bukan cookie.
/// Sesi akun DB yang masih FirstLogin=true (kata sandi direset lewat
/// ADMIN_RESET_PASSWORD) HANYA boleh: POST /login, GET /login/first-login,
/// GET /login.html + aset login (sudah publik), POST
/// /admin/account/change-password, POST /logout, GET /csrf — sisanya → 403
/// JSON WP-AUTH-012 sampai kata sandi direset itu diganti. Sesi legacy
/// (tanpa username) tidak kena aturan ini; bila AdminAccountService tidak
/// disuntikkan (null), enforcement ini dilewati supaya tes yang membangun
/// middleware langsung tanpa service itu tidak rusak.
/// </summary>
public sealed class AdminAuthMiddleware
{
    private readonly RequestDelegate _next;
    private readonly AdminAuthService _auth;
    private readonly AdminAccountService? _accounts;

    public AdminAuthMiddleware(RequestDelegate next, AdminAuthService auth, AdminAccountService? accounts = null)
    {
        _next = next;
        _auth = auth;
        _accounts = accounts;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var path = context.Request.Path.Value ?? string.Empty;
        var method = context.Request.Method;

        if (IsPublic(path, method) || IsClientAuthenticated(path, method))
        {
            await _next(context);
            return;
        }

        var sessionToken = context.Request.Cookies[AdminAuthService.CookieName];
        if (!_auth.ValidateSession(sessionToken))
        {
            // Route API dashboard → 401 JSON (kontrak 401 untuk apiFetch).
            // Kode WP-AUTH-008: akses tanpa sesi admin yang valid.
            if (IsApiPath(path))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync("""{"error":"Unauthorized","code":"WP-AUTH-008"}""");
                return;
            }

            // Halaman / file statis → arahkan ke halaman login.
            context.Response.Redirect("/login");
            return;
        }

        // H-D2: POST state-changing di balik cookie wajib membawa
        // X-CSRF-Token yang cocok dengan token sesi — SameSite=Lax saja
        // tidak cukup (cookie Lax masih terkirim pada navigasi top-level).
        // Kode WP-AUTH-003: CSRF tidak valid / hilang.
        if (IsCsrfProtectedPost(path, method)
            && !_auth.ValidateCsrfToken(sessionToken, context.Request.Headers["X-CSRF-Token"].ToString()))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync("""{"error":"CSRF token tidak valid.","code":"WP-AUTH-003"}""");
            return;
        }

        // Tugas C: sesi akun DB yang masih FirstLogin=true wajib ganti kata
        // sandi default dulu — hanya jalur ganti kata sandi (dan logout /
        // csrf) yang diizinkan. GET /csrf HARUS diizinkan supaya frontend
        // bisa mengambil token CSRF untuk memanggil change-password; tanpa
        // ini admin terkunci (tidak bisa ganti kata sandi).
        if (_accounts is not null
            && _auth.TryGetSessionUsername(sessionToken, out var sessionUsername)
            && !string.IsNullOrEmpty(sessionUsername)
            && _accounts.GetAccount(sessionUsername) is { FirstLogin: true }
            && !IsAllowedDuringFirstLogin(path, method))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync("""{"error":"Wajib ganti kata sandi default terlebih dahulu.","code":"WP-AUTH-012"}""");
            return;
        }

        await _next(context);
    }

    /// <summary>Jalur yang tetap diizinkan untuk sesi FirstLogin (Tugas C):
    /// ganti kata sandi, logout, ambil CSRF, dan jalur login yang memang
    /// sudah publik (tercantum di sini supaya aturannya eksplisit walau
    /// IsPublic sudah membebaskannya sebelum sesi diperiksa).</summary>
    private static bool IsAllowedDuringFirstLogin(string path, string method)
    {
        if (path.Equals("/login", StringComparison.OrdinalIgnoreCase)
            && HttpMethods.IsPost(method))
        {
            return true;
        }

        if (path.Equals("/login/first-login", StringComparison.OrdinalIgnoreCase)
            && HttpMethods.IsGet(method))
        {
            return true;
        }

        if (path.Equals("/login.html", StringComparison.OrdinalIgnoreCase)
            && HttpMethods.IsGet(method))
        {
            return true;
        }

        if (path.Equals("/csrf", StringComparison.OrdinalIgnoreCase)
            && HttpMethods.IsGet(method))
        {
            return true;
        }

        if (path.Equals("/logout", StringComparison.OrdinalIgnoreCase)
            && HttpMethods.IsPost(method))
        {
            return true;
        }

        if (path.Equals("/admin/account/change-password", StringComparison.OrdinalIgnoreCase)
            && HttpMethods.IsPost(method))
        {
            return true;
        }

        return false;
    }

    private static bool IsApiPath(string path)
    {
        return path.StartsWith("/clients", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/config", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/rules", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/inventory", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/admin", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/logout", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/csrf", StringComparison.OrdinalIgnoreCase)
            // Jalur berakhiran /config apa pun dianggap API (bukan halaman):
            // GET /x/config tanpa sesi dijawab 401 JSON, bukan 302 — lihat
            // IsClientAuthenticated (hanya /clients/{id}/config yang bebas).
            || path.EndsWith("/config", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsCsrfProtectedPost(string path, string method)
    {
        if (!HttpMethods.IsPost(method))
        {
            return false;
        }
        if (path.Equals("/rules", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/config", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/logout", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        // Semua POST /admin/... mengubah state (akun, token) — wajib CSRF.
        if (path.StartsWith("/admin/", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/admin", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        // POST /clients/{id}/rename dan POST /clients/{id}/config — pola
        // eksak 3 segmen (Fase 2.1, S-2): jangan EndsWith sembarangan.
        if (IsClientConfigPath(path) || IsClientRenamePath(path))
        {
            return true;
        }
        return false;
    }

    /// <summary>True bila path persis /clients/{id}/config (3 segmen).
    /// Pencocokan eksak, bukan EndsWith — S-2 (Fase 2.1).</summary>
    internal static bool IsClientConfigPath(string path)
    {
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length == 3
            && segments[0].Equals("clients", StringComparison.OrdinalIgnoreCase)
            && segments[2].Equals("config", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True bila path persis /clients/{id}/rename (3 segmen).</summary>
    internal static bool IsClientRenamePath(string path)
    {
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length == 3
            && segments[0].Equals("clients", StringComparison.OrdinalIgnoreCase)
            && segments[2].Equals("rename", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPublic(string path, string method)
    {
        if (path.Equals("/health", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (path.Equals("/login", StringComparison.OrdinalIgnoreCase)
            && (HttpMethods.IsGet(method) || HttpMethods.IsPost(method)))
        {
            return true;
        }

        // GET /login/first-login: publik, tanpa sesi — halaman login
        // belum login; handler hanya menjawab { needs_setup } (tidak ada
        // kredensial awal lagi).
        if (path.Equals("/login/first-login", StringComparison.OrdinalIgnoreCase)
            && HttpMethods.IsGet(method))
        {
            return true;
        }

        // POST /login/setup: publik, tanpa sesi — instalasi baru membuat
        // akun admin pertama di sini; handler sendiri menolak (409) bila
        // sudah ada akun.
        if (path.Equals("/login/setup", StringComparison.OrdinalIgnoreCase)
            && HttpMethods.IsPost(method))
        {
            return true;
        }

        // Aset halaman login (login.html mandiri: CSS + JS inline, tanpa
        // aset eksternal; hanya file ini yang dibuka).
        if (path.Equals("/login.html", StringComparison.OrdinalIgnoreCase)
            && HttpMethods.IsGet(method))
        {
            return true;
        }

        // CATATAN 4c: DUA aset peta login — file .webp terpisah yang dipakai
        // login.html sebagai <img> dan dashboard sebagai background samar
        // (styles.css body::before). Path persis, GET saja; /assets/* yang
        // lain tetap butuh sesi (tanpa ini, gambar login 302 ke /login dan
        // transisi login → dashboard tidak punya gambar untuk disatukan).
        // 1600 tetap dibuka karena masih dirujuk halaman lama/cache;
        // 3200 untuk background fullscreen + login baru.
        if (path.Equals("/assets/login-sangihe-topografi-gelap-1600.webp", StringComparison.OrdinalIgnoreCase)
            && HttpMethods.IsGet(method))
        {
            return true;
        }

        if (path.Equals("/assets/login-sangihe-topografi-gelap-3200.webp", StringComparison.OrdinalIgnoreCase)
            && HttpMethods.IsGet(method))
        {
            return true;
        }

        // Banua Wuhu (28 Des 2026): kontur + font Inter dipakai login.html
        // (inline <style>) dan styles.css (.kontur + @font-face) — keduanya
        // dimuat SEBELUM login, jadi path persis ini dibuka, GET saja.
        // Aset kontur 1600/3200 di atas tetap dibuka (halaman lama/cache).
        if (path.Equals("/assets/kontur-sangihe-banua-wuhu-3200.webp", StringComparison.OrdinalIgnoreCase)
            && HttpMethods.IsGet(method))
        {
            return true;
        }

        if (path.Equals("/assets/inter-var.woff2", StringComparison.OrdinalIgnoreCase)
            && HttpMethods.IsGet(method))
        {
            return true;
        }

        // Font paksa Inter: Inter tertanam di server
        // (/fonts/inter-variable.woff2 + /font-paksa-inter.css) dipakai
        // SEMUA halaman termasuk login — keduanya dimuat SEBELUM login,
        // jadi path persis ini dibuka, GET saja. Tanpa ini, login.html
        // tidak mendapat font paksa (302 ke /login) dan jatuh ke monospace
        // bila font perangkat tidak ada.
        if (path.Equals("/font-paksa-inter.css", StringComparison.OrdinalIgnoreCase)
            && HttpMethods.IsGet(method))
        {
            return true;
        }

        if (path.Equals("/fonts/inter-variable.woff2", StringComparison.OrdinalIgnoreCase)
            && HttpMethods.IsGet(method))
        {
            return true;
        }

        // Favicon pulse dipakai semua halaman termasuk login — dimuat
        // SEBELUM login, jadi path persis ini dibuka, GET saja.
        if (path.Equals("/favicon.svg", StringComparison.OrdinalIgnoreCase)
            && HttpMethods.IsGet(method))
        {
            return true;
        }

        return false;
    }

    private static bool IsClientAuthenticated(string path, string method)
    {
        // POST /ingest/{clientId}/{artifactType}/{date} — auth Bearer (TokenStore).
        if (path.StartsWith("/ingest/", StringComparison.OrdinalIgnoreCase)
            && HttpMethods.IsPost(method))
        {
            return true;
        }

        // POST /live/{clientId} — auth Bearer (TokenStore).
        if (path.StartsWith("/live/", StringComparison.OrdinalIgnoreCase)
            && HttpMethods.IsPost(method))
        {
            return true;
        }

        // GET /clients/{id}/config — auth Bearer (TokenStore), dipakai Agent.
        // EKSKAK 3 segmen (Fase 2.1, S-2): dulu EndsWith("/config") membuat
        // GET path APA PUN berakhiran /config (mis. /x/config) lolos tanpa
        // sesi — kini hanya pola ini yang dibebaskan.
        if (IsClientConfigPath(path) && HttpMethods.IsGet(method))
        {
            return true;
        }

        // POST /pairing/verify — kode pairing 6 digit dari PC (tanpa sesi
        // admin); dilindungi batas 3 percobaan + sesi 5 menit + sekali
        // pakai di PairingStore, dan semua percobaan dicatat di audit.
        if (path.Equals("/pairing/verify", StringComparison.OrdinalIgnoreCase)
            && HttpMethods.IsPost(method))
        {
            return true;
        }

        // GET /client/updates/manifest + GET /client/updates/package/{version}
        // — auth Bearer (TokenStore), dipakai Service untuk update Agent
        // (Fase 3.3). Prefix /client/updates/ eksak: /client/updates (tanpa
        // segmen berikut) dan /client/... lainnya tetap wajib sesi admin.
        if (path.StartsWith("/client/updates/", StringComparison.OrdinalIgnoreCase)
            && HttpMethods.IsGet(method))
        {
            return true;
        }

        return false;
    }
}
