using System.Text.Json;
using Microsoft.Extensions.Logging;
using WorkPulse.Server.Auth;

namespace WorkPulse.Server.Endpoints;

/// <summary>
/// Opsi cookie sesi admin. Secure HANYA true bila aplikasi berjalan di
/// belakang TLS (lihat M-O2): di HTTP polos cookie Secure tidak pernah
/// dikirim browser, jadi dashboard tidak bisa login. Default false —
/// JANGAN ubah jadi true sebelum TLS di LAN aktif. Diatur lewat
/// konfigurasi WorkPulse:CookieSecure atau env WORKPULSE_COOKIE_SECURE.
/// </summary>
public sealed record AdminCookieOptions(bool Secure = false);

/// <summary>
/// Login admin tunggal untuk dashboard:
/// - GET /login → redirect 302 ke /login.html (satu sumber halaman login).
/// - POST /login {password} → 200 + cookie sesi HttpOnly + csrfToken bila
///   cocok; 401 bila salah; 429 bila IP terkunci (5 gagal / 15 menit).
/// - POST /login {username, password} → login akun DB (Fase 2.3/2.9, hash
///   ber-salt PBKDF2). Tanpa username → jalur legacy hash env; bila legacy
///   sudah dimatikan lewat migrasi → coba akun DB "admin" (Settings, supaya
///   halaman login password-only tetap jalan sesudah ganti kata sandi).
/// - GET /csrf → token CSRF milik sesi saat ini (butuh cookie sesi valid).
/// - POST /logout → cabut sesi (cookie tidak lagi berlaku) + hapus cookie.
/// - GET /login/first-login → publik (Tugas C): kredensial awal hanya bila
///   Admin utama masih FirstLogin (kata sandi awal yang berlaku: env bila
///   diset, bila tidak kata sandi awal default).
/// - POST /login akun DB yang FirstLogin=true → respons membawa
///   requires_password_change: true (enforcement di AdminAuthMiddleware).
/// Login berhasil/gagal, logout, dan IP terkunci dicatat (audit log, M-S6).
/// </summary>
public sealed class LoginEndpoints
{
    private readonly AdminAuthService _auth;
    private readonly AdminAccountService _accounts;
    private readonly ILogger<LoginEndpoints> _logger;
    private readonly AdminCookieOptions _cookieOptions;

    public LoginEndpoints(AdminAuthService auth, AdminAccountService accounts, ILogger<LoginEndpoints> logger, AdminCookieOptions cookieOptions)
    {
        _auth = auth;
        _accounts = accounts;
        _logger = logger;
        _cookieOptions = cookieOptions;
    }

    public IResult GetLogin() => Results.Redirect("/login.html");

    public async Task<IResult> HandleLoginAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        var ip = request.HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";

        string? password;
        string? username;
        try
        {
            using var reader = new StreamReader(request.Body);
            var body = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            password = doc.RootElement.TryGetProperty("password", out var passwordProp)
                && passwordProp.ValueKind == JsonValueKind.String
                ? passwordProp.GetString()
                : null;
            // Username OPSIONAL (Fase 2.3): ada = login akun DB; tidak ada =
            // jalur legacy (login.html lama hanya mengirim password).
            username = doc.RootElement.TryGetProperty("username", out var usernameProp)
                && usernameProp.ValueKind == JsonValueKind.String
                ? usernameProp.GetString()
                : null;
        }
        catch (JsonException)
        {
            return Results.Json(new { error = "Body JSON tidak valid." }, statusCode: 400);
        }

        if (_auth.IsLocked(ip))
        {
            var retryAfter = _auth.LockedRetryAfterSeconds(ip);
            request.HttpContext.Response.Headers.RetryAfter = retryAfter.ToString();
            _logger.LogWarning("Login admin ditolak (terkunci) dari {Ip}", ip);
            return Results.Json(
                new { error = "Terlalu banyak percobaan gagal. Coba lagi dalam 15 menit.", code = "WP-AUTH-001" },
                statusCode: 429);
        }

        // Resolusi kredensial (Fase 2.3, + fallback Settings):
        // - username terisi → akun DB (PBKDF2). Akun tidak ada / kata sandi
        //   salah → 401 yang sama (jangan bocorkan keberadaan akun).
        // - tanpa username → hash env legacy, KECUALI login legacy sudah
        //   dimatikan lewat migrasi → coba akun DB "admin" (PBKDF2); bila
        //   tidak cocok → 401. Halaman login password-only tetap jalan
        //   sesudah ganti kata sandi (tanpa mengunci siapa pun keluar).
        // Pesan gagal dibuat sama di semua cabang supaya tidak bisa
        // dibedakan apakah yang salah username, kata sandi, atau jalur.
        string? sessionUsername;
        // Tugas C: akun DB yang masih FirstLogin=true wajib ganti kata
        // sandi default — flag ini dibawa di respons login supaya frontend
        // tahu; enforcement-nya di AdminAuthMiddleware (WP-AUTH-012).
        // Sesi legacy tidak mendapat flag ini.
        var requiresPasswordChange = false;
        if (!string.IsNullOrWhiteSpace(username))
        {
            var normalized = AdminAccountService.NormalizeUsername(username);
            var account = _accounts.GetAccount(normalized);
            if (account is null || !PasswordHasher.Verify(password ?? "", account.PasswordHash))
            {
                _auth.RecordFailure(ip);
                _logger.LogWarning("Login admin gagal dari {Ip} (akun DB)", ip);
                return Results.Json(new { error = "Kata sandi salah.", code = "WP-AUTH-001" }, statusCode: 401);
            }

            sessionUsername = normalized;
            requiresPasswordChange = account.FirstLogin;
        }
        else
        {
            if (_accounts.IsLegacyLoginDisabled())
            {
                var admin = _accounts.GetAccount("admin");
                if (admin is null || !PasswordHasher.Verify(password ?? "", admin.PasswordHash))
                {
                    _auth.RecordFailure(ip);
                    _logger.LogWarning("Login admin gagal dari {Ip} (login legacy sudah dimatikan)", ip);
                    return Results.Json(new { error = "Kata sandi salah.", code = "WP-AUTH-001" }, statusCode: 401);
                }

                sessionUsername = "admin";
                requiresPasswordChange = admin.FirstLogin;
            }
            else
            {
                if (!_auth.VerifyPassword(password))
                {
                    _auth.RecordFailure(ip);
                    _logger.LogWarning("Login admin gagal dari {Ip}", ip);
                    return Results.Json(new { error = "Kata sandi salah.", code = "WP-AUTH-001" }, statusCode: 401);
                }

                sessionUsername = null;
            }
        }

        _auth.ResetFailures(ip);
        _logger.LogInformation("Login admin berhasil dari {Ip} (akun: {Username})", ip, sessionUsername ?? "(legacy)");
        var token = _auth.CreateSession(sessionUsername);
        // Token CSRF sesi: dashboard mengirimnya di header X-CSRF-Token
        // pada POST state-changing (kontrak H-D2).
        _auth.TryGetCsrfToken(token, out var csrfToken);
        var options = new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Path = "/",
            Expires = DateTimeOffset.UtcNow.Add(AdminAuthService.SessionLifetime),
            // Secure dari konfigurasi (default false): server berjalan HTTP
            // polos di LAN; cookie Secure tidak akan pernah dikirim browser
            // lewat HTTP. Aktifkan hanya bila TLS sudah berjalan.
            Secure = _cookieOptions.Secure,
        };
        return Results.Json(new { ok = true, csrfToken, username = sessionUsername, requires_password_change = requiresPasswordChange }, statusCode: 200)
            .AddCookie(AdminAuthService.CookieName, token, options);
    }

    /// <summary>
    /// GET /login/first-login (PUBLIK, tanpa sesi — halaman login belum
    /// login): kembalikan kredensial awal hanya bila Admin utama ada DAN
    /// FirstLogin=true; kata sandi yang dikembalikan adalah kata sandi awal
    /// yang berlaku (env bila diset, bila tidak kata sandi awal default).
    /// Selain itu { first_login: false } tanpa kredensial.
    /// Kembalikan BOTH `password` dan `initial_password` dengan nilai yang
    /// sama: frontend live (login.html) membaca
    /// `data.password`, sedangkan spesifikasi tugas menyebut
    /// `initial_password` — mengembalikan keduanya memenuhi keduanya.
    /// Kata sandi awal yang berlaku dibaca tiap request (bukan disuntik
    /// lewat opsi): nilainya hanya relevan saat first-login dan tidak
    /// boleh di-cache di memori server; tes mengatur env var di sekitar
    /// request. Kata sandi TIDAK PERNAH masuk log di sini.
    /// </summary>
    public IResult HandleFirstLogin()
    {
        var main = _accounts.GetMainAdmin();
        if (main is null || !main.FirstLogin)
        {
            return Results.Ok(new { first_login = false });
        }

        var initial = AdminAccountService.EffectiveInitialPassword();

        return Results.Ok(new
        {
            first_login = true,
            username = main.Username,
            password = initial,
            initial_password = initial,
        });
    }

    /// <summary>
    /// GET /csrf: kembalikan token CSRF milik sesi saat ini, supaya
    /// dashboard (app.js) bisa mendapat token tanpa bergantung pada
    /// login.html — login terjadi di sana dan file itu tidak boleh disentuh
    /// (redesign-nya on hold). Butuh cookie sesi valid: middleware sudah
    /// memvalidasi sesi sebelum sampai ke sini (tanpa cookie → 401 JSON,
    /// seperti route API lain); cabang 401 di sini hanya pengaman bila sesi
    /// kedaluwarsa di antara middleware dan handler.
    /// </summary>
    public IResult HandleGetCsrf(HttpRequest request)
    {
        var token = request.Cookies[AdminAuthService.CookieName];
        if (!_auth.TryGetCsrfToken(token, out var csrfToken) || csrfToken is null)
        {
            return Results.Json(new { error = "Unauthorized", code = "WP-AUTH-008" }, statusCode: 401);
        }
        return Results.Json(new { csrfToken });
    }

    /// <summary>
    /// POST /logout: cabut sesi di sisi server (cookie tidak lagi berlaku)
    /// lalu hapus cookie di browser. Idempotent: sesi yang sudah tidak ada
    /// tetap dijawab 200. Dijaga CSRF oleh middleware (butuh X-CSRF-Token).
    /// </summary>
    public IResult HandleLogout(HttpRequest request)
    {
        var ip = request.HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var token = request.Cookies[AdminAuthService.CookieName];
        var revoked = _auth.RevokeSession(token);
        _logger.LogInformation("Logout admin dari {Ip} (sesi dicabut: {Revoked})", ip, revoked);
        request.HttpContext.Response.Cookies.Delete(AdminAuthService.CookieName);
        return Results.Json(new { ok = true }, statusCode: 200);
    }
}

/// <summary>Helper kecil: Results.Json tidak punya AddCookie — tempel cookie ke hasil.</summary>
internal static class LoginResultExtensions
{
    public static IResult AddCookie(this IResult result, string name, string value, CookieOptions options)
    {
        return new CookieResult(result, name, value, options);
    }

    private sealed class CookieResult : IResult
    {
        private readonly IResult _inner;
        private readonly string _name;
        private readonly string _value;
        private readonly CookieOptions _options;

        public CookieResult(IResult inner, string name, string value, CookieOptions options)
        {
            _inner = inner;
            _name = name;
            _value = value;
            _options = options;
        }

        public async Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.Cookies.Append(_name, _value, _options);
            await _inner.ExecuteAsync(httpContext);
        }
    }
}
