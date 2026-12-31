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
/// - POST /login/setup (publik, tanpa sesi — instalasi baru): buat akun
///   admin PERTAMA {username, password}; hanya berhasil bila belum ada akun
///   sama sekali (bila sudah ada → 409). Akun jadi Admin utama,
///   FirstLogin=false, dan sesi langsung dibuat — respons sama seperti
///   POST /login sehingga UI langsung ke dashboard. Setup terjadi sekali
///   saja: sesudah akun dibuat, endpoint ini selalu 409.
/// - GET /csrf → token CSRF milik sesi saat ini (butuh cookie sesi valid).
/// - POST /logout → cabut sesi (cookie tidak lagi berlaku) + hapus cookie.
/// - GET /login/first-login → publik: { needs_setup: true } bila server
///   belum punya akun admin sama sekali (instalasi baru — tampilkan form
///   setup akun admin pertama), { needs_setup: false } bila sudah ada.
///   Tidak ada lagi kata sandi awal yang dikembalikan: akun admin pertama
///   dibuat lewat POST /login/setup.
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
            // Verifikasi selalu jalan (hash dummy bila akun tidak ada) agar
            // timing tidak membocorkan keberadaan username.
            var passwordOk = PasswordHasher.Verify(password ?? "", account?.PasswordHash ?? PasswordHasher.DummyHash);
            if (account is null || !passwordOk)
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
                var adminPasswordOk = PasswordHasher.Verify(password ?? "", admin?.PasswordHash ?? PasswordHasher.DummyHash);
                if (admin is null || !adminPasswordOk)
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
        return CreateSessionResponse(sessionUsername, requiresPasswordChange);
    }

    /// <summary>Bangun respons login sukses (200 + cookie sesi + csrfToken):
    /// dipakai POST /login dan POST /login/setup — bentuknya sama persis
    /// supaya UI langsung ke dashboard sesudah setup.</summary>
    private IResult CreateSessionResponse(string? username, bool requiresPasswordChange)
    {
        var token = _auth.CreateSession(username);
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
        return Results.Json(new { ok = true, csrfToken, username, requires_password_change = requiresPasswordChange }, statusCode: 200)
            .AddCookie(AdminAuthService.CookieName, token, options);
    }

    private static string? GetString(JsonElement root, string property)
    {
        return root.TryGetProperty(property, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;
    }

    /// <summary>
    /// POST /login/setup (PUBLIK, tanpa sesi — instalasi baru): buat akun
    /// admin PERTAMA. Hanya berhasil bila belum ada akun admin sama sekali;
    /// bila sudah ada, 409 { error, code: "WP-AUTH-011" } — setup terjadi
    /// SEKALI saja, dan satu-satunya jalan form setup muncul lagi adalah DB
    /// dihapus total (install baru dari nol). Username/password divalidasi
    /// dengan aturan yang sama seperti ganti-kata-sandi (ArgumentException →
    /// 400 { error, code: "WP-AUTH-011" }). Akun dibuat sebagai Admin utama
    /// dengan FirstLogin=false, lalu sesi langsung dibuat — respons sama
    /// seperti POST /login sehingga UI langsung ke dashboard. Tidak ada
    /// rate limit lockout di sini (tidak ada kredensial yang ditebak:
    /// sukses hanya sekali, sesudahnya 409; input tidak valid divalidasi
    /// murah); percobaan yang ditolak dicatat warning.
    /// </summary>
    public async Task<IResult> HandleSetupAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        string body;
        using (var reader = new StreamReader(request.Body))
        {
            body = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(body);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "POST /login/setup: body JSON tidak valid");
            return Results.Json(new { error = "Body harus berupa JSON yang valid.", code = "WP-AUTH-011" }, statusCode: 400);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Results.Json(new { error = "Body JSON harus berupa object.", code = "WP-AUTH-011" }, statusCode: 400);
            }

            var username = GetString(root, "username");
            var password = GetString(root, "password");
            if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
            {
                return Results.Json(new { error = "Field 'username' dan 'password' wajib diisi.", code = "WP-AUTH-011" }, statusCode: 400);
            }

            if (LegacyLoginActive())
            {
                // Instalasi lama dengan kredensial legacy aktif bukan
                // instalasi baru: setup publik tidak boleh melewatinya.
                _logger.LogWarning("POST /login/setup ditolak: login legacy masih aktif");
                return Results.Json(new { error = "Akun admin sudah dibuat. Silakan masuk.", code = "WP-AUTH-011" }, statusCode: 409);
            }

            try
            {
                var account = _accounts.CreateFirstMainAdmin(username, password);
                _logger.LogInformation("Setup admin pertama berhasil (akun '{Username}' jadi Admin utama)", account.Username);
                return CreateSessionResponse(account.Username, requiresPasswordChange: false);
            }
            catch (ArgumentException ex)
            {
                return Results.Json(new { error = ex.Message, code = "WP-AUTH-011" }, statusCode: 400);
            }
            catch (InvalidOperationException ex)
            {
                // Sudah ada akun admin: setup sekali saja.
                _logger.LogWarning("POST /login/setup ditolak: {Message}", ex.Message);
                return Results.Json(new { error = ex.Message, code = "WP-AUTH-011" }, statusCode: 409);
            }
        }
    }

    /// <summary>
    /// GET /login/first-login (PUBLIK, tanpa sesi — halaman login belum
    /// login): penanda apakah server ini belum punya akun admin sama sekali
    /// ({ needs_setup: true }) atau sudah ({ needs_setup: false }).
    /// Frontend memakai ini untuk memutuskan menampilkan form setup akun
    /// admin pertama atau form login biasa. Tidak ada lagi kata sandi awal
    /// yang dikembalikan — akun admin pertama dibuat lewat POST /login/setup.
    /// Setup terjadi sekali saja: sesudah akun dibuat, endpoint ini
    /// selalu menjawab needs_setup=false (kecuali DB dihapus total).
    /// </summary>
    private bool LegacyLoginActive() =>
        _auth.HasLegacyPassword && !_accounts.IsLegacyLoginDisabled();

    public IResult HandleFirstLogin()
    {
        var needsSetup = _accounts.ListAccounts().Count == 0 && !LegacyLoginActive();
        return Results.Ok(new { needs_setup = needsSetup });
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
