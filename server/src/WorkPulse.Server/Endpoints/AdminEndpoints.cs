using System.Text.Json;
using Microsoft.Extensions.Logging;
using WorkPulse.Server.Auth;
using WorkPulse.Server.Storage;

namespace WorkPulse.Server.Endpoints;

/// <summary>
/// Endpoint admin khusus (Fase 2.3/2.4/2.9) — SEMUA di balik middleware
/// sesi admin + CSRF (AdminAuthMiddleware: path /admin/... → tanpa sesi
/// 401, POST tanpa X-CSRF-Token 403). Handler di sini tidak mengulang cek
/// sesi; mereka hanya memakai identitas sesi (username) untuk menentukan
/// akun mana yang diubah.
///
/// - POST /admin/accounts/set-main {username, current_password} — tunjuk
///   Admin utama baru (Tugas B): HANYA Admin utama saat ini yang boleh
///   memanggil; sesi legacy (tanpa username) dan admin biasa → 403
///   WP-AUTH-011; target tidak ada → 404. Pemanggil wajib memasukkan
///   kata sandi sendiri (current_password, tantangan konfirmasi):
///   tidak ada/kosong → 400, salah → 401
///   "Kata sandi saat ini salah". Transfer tidak mengganti kata sandi,
///   jadi sesi tidak dicabut.
/// - GET /admin/accounts — daftar akun (tanpa hash).
/// - POST /admin/accounts {username, password} — buat akun baru.
/// - POST /admin/account/change-password {current_password, new_password,
///   username?} — ganti password sendiri; sesi legacy (tanpa username)
///   memigrasi ke akun DB + mematikan login legacy (Fase 2.3).
/// - POST /admin/accounts/delete {username} — hapus akun (Settings);
///   akun terakhir tidak bisa dihapus; sesi akun itu dicabut.
/// - POST /admin/accounts/rename {username, new_username} — ubah nama
///   akun (Settings); sumber tidak ada → 404, nama baru sudah dipakai →
///   409; penanda Admin utama ikut pindah bersama nama; sesi akun yang
///   di-rename dicabut (rename diri → requires_relogin=true).
/// - POST /admin/accounts/reset-password {username, new_password} — reset
///   kata sandi akun LAIN, HANYA oleh Admin utama
///   (sesi legacy / admin biasa → 403); akun sendiri wajib
///   lewat change-password (butuh kata sandi lama).
/// - GET /admin/tokens — daftar client_id terdaftar.
/// - POST /admin/tokens/issue {client_id?} — terbitkan token untuk
///   client BARU (Fase 3.2); client_id kosong → GUID baru; duplikat → 409.
/// - POST /admin/tokens/rotate {client_id} — token baru (ditampilkan
///   sekali), token lama langsung dicabut (M-O7).
/// - POST /admin/tokens/revoke {client_id} — cabut token (M-O7).
/// - POST /admin/tokens/reload — baca ulang tokens.json (WP-UPL-018).
/// - POST /admin/clients/delete {clientId, name} — hapus koneksi/
///   registrasi satu PC; name wajib sama persis
///   dengan yang tampil di Daftar PC (case sensitive), kalau tidak 400;
///   client tidak dikenal → 404. Menghapus token, alias, data aktivitas
///   + JSONL, dan registrasi nama pairing; dicatat di audit_log.
///
/// Semua galat validasi memakai kode WP-AUTH-011 (akun) / WP-UPL-019
/// (token) / WP-CLT-001 (hapus PC); kata sandi dan token TIDAK PERNAH
/// masuk log maupun respons (kecuali token baru hasil rotasi, yang memang
/// harus ditampilkan sekali).
/// </summary>
public sealed class AdminEndpoints
{
    private readonly AdminAuthService _auth;
    private readonly AdminAccountService _accounts;
    private readonly SqliteStorage _sqlite;
    private readonly TokenStore _tokenStore;
    private readonly PairingNameStore _names;
    private readonly JsonlStorage _jsonl;
    private readonly ILogger<AdminEndpoints> _logger;

    public AdminEndpoints(
        AdminAuthService auth,
        AdminAccountService accounts,
        SqliteStorage sqlite,
        TokenStore tokenStore,
        PairingNameStore names,
        JsonlStorage jsonl,
        ILogger<AdminEndpoints> logger)
    {
        _auth = auth ?? throw new ArgumentNullException(nameof(auth));
        _accounts = accounts ?? throw new ArgumentNullException(nameof(accounts));
        _sqlite = sqlite ?? throw new ArgumentNullException(nameof(sqlite));
        _tokenStore = tokenStore ?? throw new ArgumentNullException(nameof(tokenStore));
        _names = names ?? throw new ArgumentNullException(nameof(names));
        _jsonl = jsonl ?? throw new ArgumentNullException(nameof(jsonl));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    // ================= Akun admin (Fase 2.3/2.9) =================

    public IResult ListAccounts()
    {
        var accounts = _accounts.ListAccounts().Select(a => new
        {
            username = a.Username,
            is_main_admin = a.IsMainAdmin,
            first_login = a.FirstLogin,
            created_at = a.CreatedAt.ToString("O"),
            updated_at = a.UpdatedAt.ToString("O"),
        });
        return Results.Ok(new { accounts });
    }

    /// <summary>
    /// Tunjuk Admin utama baru (Tugas B) — POST /admin/accounts/set-main
    /// {username, current_password}. HANYA Admin utama saat ini yang boleh
    /// memanggil: sesi legacy (tanpa username) → 403; akun sesi bukan
    /// Admin utama → 403; keduanya kode WP-AUTH-011 (kode akun yang sudah
    /// ada — WP-AUTH-012 dicadangkan untuk enforcement wajib-ganti-kata-sandi
    /// di middleware). Pemanggil wajib memasukkan kata sandi sendiri
    /// (current_password, tantangan konfirmasi): tidak ada/kosong → 400;
    /// salah → 401 "Kata sandi saat
    /// ini salah" (sama seperti change-password). Kata sandi diverifikasi
    /// terhadap akun PEMANGGIL, bukan akun target. Target tidak ada → 404.
    /// Transfer tidak mengganti kata sandi, jadi tidak ada sesi yang
    /// dicabut. Dicatata di Catatan perubahan.
    /// </summary>
    public async Task<IResult> SetMainAdminAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        string? username;
        string? currentPassword;
        try
        {
            using var reader = new StreamReader(request.Body);
            var body = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return BadAccount("Body JSON harus berupa object.");
            }

            username = GetString(doc.RootElement, "username");
            currentPassword = GetString(doc.RootElement, "current_password");
        }
        catch (JsonException)
        {
            return BadAccount("Body JSON tidak valid.");
        }

        if (string.IsNullOrWhiteSpace(username))
        {
            return BadAccount("Field 'username' wajib diisi.");
        }

        var sessionToken = request.Cookies[AdminAuthService.CookieName];
        if (!_auth.TryGetSessionUsername(sessionToken, out var sessionUsername)
            || string.IsNullOrEmpty(sessionUsername))
        {
            return Results.Json(
                new { error = "Sesi legacy tidak bisa menunjuk Admin utama.", code = "WP-AUTH-011" },
                statusCode: 403);
        }

        var currentMain = _accounts.GetMainAdmin();
        if (currentMain is null
            || !string.Equals(currentMain.Username, sessionUsername, StringComparison.OrdinalIgnoreCase))
        {
            return Results.Json(
                new { error = "Hanya Admin utama yang bisa menunjuk Admin utama lain.", code = "WP-AUTH-011" },
                statusCode: 403);
        }

        // Tantangan kata sandi: dicek sesudah
        // otorisasi pemanggil supaya penolakan 403 untuk bukan-Admin utama
        // tidak berubah, dan sebelum lookup target supaya keberadaan
        // target tidak bisa diprobe tanpa kata sandi Admin utama.
        if (string.IsNullOrEmpty(currentPassword))
        {
            return BadAccount("Field 'current_password' wajib diisi.");
        }

        if (!_accounts.VerifyAccountPassword(sessionUsername, currentPassword))
        {
            return Results.Json(new { error = "Kata sandi saat ini salah.", code = "WP-AUTH-011" }, statusCode: 401);
        }

        var normalized = AdminAccountService.NormalizeUsername(username);
        if (_accounts.GetAccount(normalized) is null)
        {
            return Results.Json(new { error = $"Akun '{normalized}' tidak ditemukan.", code = "WP-AUTH-011" }, statusCode: 404);
        }

        var main = _accounts.SetMainAdmin(normalized);
        var actor = AuditLog.Actor(_auth, request);
        _sqlite.AddAuditEntry(actor, $"menunjuk {main.Username} sebagai Admin utama");
        _logger.LogInformation("Admin utama dipindah ke '{Username}' oleh '{Actor}' (WP-AUTH-011)", main.Username, actor);
        return Results.Ok(new { ok = true, main_admin = main.Username });
    }

    public async Task<IResult> CreateAccountAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        string? username;
        string? password;
        try
        {
            using var reader = new StreamReader(request.Body);
            var body = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return BadAccount("Body JSON harus berupa object.");
            }

            username = GetString(doc.RootElement, "username");
            password = GetString(doc.RootElement, "password");
        }
        catch (JsonException)
        {
            return BadAccount("Body JSON tidak valid.");
        }

        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
        {
            return BadAccount("Field 'username' dan 'password' wajib diisi.");
        }

        try
        {
            var account = _accounts.CreateAccount(username, password);
            var actor = AuditLog.Actor(_auth, request);
            _sqlite.AddAuditEntry(actor, $"membuat akun {account.Username}");
            _logger.LogInformation("Akun admin '{Username}' dibuat (WP-AUTH-011)", account.Username);
            return Results.Json(
                new { username = account.Username, created_at = account.CreatedAt.ToString("O") },
                statusCode: 201);
        }
        catch (ArgumentException ex)
        {
            return BadAccount(ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            // Nama sudah ada — 409 (konflik), bukan 400.
            return Results.Json(new { error = ex.Message, code = "WP-AUTH-011" }, statusCode: 409);
        }
    }

    public async Task<IResult> ChangePasswordAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        string? currentPassword;
        string? newPassword;
        string? bodyUsername;
        try
        {
            using var reader = new StreamReader(request.Body);
            var body = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return BadAccount("Body JSON harus berupa object.");
            }

            currentPassword = GetString(doc.RootElement, "current_password");
            newPassword = GetString(doc.RootElement, "new_password");
            bodyUsername = GetString(doc.RootElement, "username");
        }
        catch (JsonException)
        {
            return BadAccount("Body JSON tidak valid.");
        }

        if (string.IsNullOrEmpty(currentPassword) || string.IsNullOrEmpty(newPassword))
        {
            return BadAccount("Field 'current_password' dan 'new_password' wajib diisi.");
        }

        var sessionToken = request.Cookies[AdminAuthService.CookieName];
        _auth.TryGetSessionUsername(sessionToken, out var sessionUsername);

        try
        {
            string changedUsername;
            if (!string.IsNullOrEmpty(sessionUsername))
            {
                // Sesi akun DB: hanya akunnya sendiri yang boleh diubah;
                // field username di body diabaikan (tidak bisa mengubah
                // akun orang lain lewat sesi sendiri).
                _accounts.ChangeAccountPassword(sessionUsername, currentPassword, newPassword);
                changedUsername = sessionUsername;
                _auth.RevokeSessionsForUser(sessionUsername);
            }
            else
            {
                // Sesi legacy (hash env): kata sandi saat ini diverifikasi
                // terhadap hash env; kata sandi baru disimpan sebagai akun
                // DB (nama default "admin") dan login legacy dimatikan —
                // sejak ini kata sandi lama DITOLAK (Fase 2.3).
                if (!_auth.VerifyPassword(currentPassword))
                {
                    return Results.Json(new { error = "Kata sandi saat ini salah.", code = "WP-AUTH-011" }, statusCode: 401);
                }

                var target = string.IsNullOrWhiteSpace(bodyUsername) ? "admin" : bodyUsername;
                var account = _accounts.MigrateLegacyPassword(target, newPassword);
                changedUsername = account.Username;
                _auth.RevokeSessionsForUser(null);
                _auth.RevokeSessionsForUser(changedUsername);
            }

            _logger.LogInformation("Kata sandi akun admin '{Username}' diganti (WP-AUTH-011)", changedUsername);
            var actor = AuditLog.Actor(_auth, request);
            _sqlite.AddAuditEntry(actor, $"mengganti kata sandi akun {changedUsername}");
            // Semua sesi akun itu (termasuk sesi saat ini) dicabut — admin
            // harus login ulang dengan kata sandi baru.
            return Results.Ok(new { ok = true, username = changedUsername, requires_relogin = true });
        }
        catch (ArgumentException ex)
        {
            return BadAccount(ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return Results.Json(new { error = ex.Message, code = "WP-AUTH-011" }, statusCode: 401);
        }
    }

    /// <summary>
    /// Hapus akun admin (Settings). Akun terakhir tidak bisa dihapus (409)
    /// dan Admin utama tidak bisa dihapus sebelum menunjuk Admin utama lain
    /// (409, Tugas B) — kedua guard dilempar service dan diteruskan di sini.
    /// Semua sesi akun yang dihapus dicabut — termasuk bila admin menghapus
    /// akunnya sendiri selagi akun lain masih ada (ia harus login ulang
    /// dengan akun lain). Dicatata di Catatan perubahan.
    /// </summary>
    public async Task<IResult> DeleteAccountAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        string? username;
        try
        {
            using var reader = new StreamReader(request.Body);
            var body = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return BadAccount("Body JSON harus berupa object.");
            }

            username = GetString(doc.RootElement, "username");
        }
        catch (JsonException)
        {
            return BadAccount("Body JSON tidak valid.");
        }

        if (string.IsNullOrWhiteSpace(username))
        {
            return BadAccount("Field 'username' wajib diisi.");
        }

        var normalized = AdminAccountService.NormalizeUsername(username);
        if (_accounts.GetAccount(normalized) is null)
        {
            return Results.Json(new { error = $"Akun '{normalized}' tidak ditemukan.", code = "WP-AUTH-011" }, statusCode: 404);
        }

        try
        {
            _accounts.DeleteAccount(normalized);
        }
        catch (InvalidOperationException ex)
        {
            // Akun terakhir / Admin utama — 409 (konflik dengan keadaan),
            // bukan 400. Pesan service diteruskan apa adanya.
            return Results.Json(new { error = ex.Message, code = "WP-AUTH-011" }, statusCode: 409);
        }

        _auth.RevokeSessionsForUser(normalized);
        var actor = AuditLog.Actor(_auth, request);
        _sqlite.AddAuditEntry(actor, $"menghapus akun {normalized}");
        _logger.LogInformation("Akun admin '{Username}' dihapus oleh '{Actor}' (WP-AUTH-011)", normalized, actor);
        return Results.Ok(new { ok = true, username = normalized });
    }

    /// <summary>
    /// Ubah nama akun admin (Settings) — POST /admin/accounts/rename
    /// {username, new_username}. Hanya Admin utama yang boleh me-rename
    /// akun lain; admin biasa hanya akunnya sendiri (selaras UI);
    /// sesi legacy tidak boleh me-rename siapa pun. Sumber tidak ada → 404; nama baru
    /// sudah dipakai → 409; nama baru tidak valid → 400. Penanda Admin
    /// utama ikut pindah bersama nama (flag di baris yang sama). Semua
    /// sesi akun yang di-rename dicabut — bila me-rename akun sendiri,
    /// respons membawa requires_relogin=true. Dicatata di Catatan
    /// perubahan. Aktor dihitung SEBELUM sesi dicabut supaya entri audit
    /// tetap membawa nama pelaku yang benar bila ia me-rename dirinya
    /// sendiri.
    /// </summary>
    public async Task<IResult> RenameAccountAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        string? username;
        string? newUsername;
        try
        {
            using var reader = new StreamReader(request.Body);
            var body = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return BadAccount("Body JSON harus berupa object.");
            }

            username = GetString(doc.RootElement, "username");
            newUsername = GetString(doc.RootElement, "new_username");
        }
        catch (JsonException)
        {
            return BadAccount("Body JSON tidak valid.");
        }

        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(newUsername))
        {
            return BadAccount("Field 'username' dan 'new_username' wajib diisi.");
        }

        var oldNormalized = AdminAccountService.NormalizeUsername(username);
        var newNormalized = AdminAccountService.NormalizeUsername(newUsername);

        var callerToken = request.Cookies[AdminAuthService.CookieName];
        _auth.TryGetSessionUsername(callerToken, out var callerUsername);
        var callerIsMain = !string.IsNullOrEmpty(callerUsername)
            && _accounts.GetMainAdmin() is { } mainAdmin
            && string.Equals(mainAdmin.Username, callerUsername, StringComparison.OrdinalIgnoreCase);
        var callerIsSelf = !string.IsNullOrEmpty(callerUsername)
            && string.Equals(callerUsername, oldNormalized, StringComparison.OrdinalIgnoreCase);
        if (!callerIsMain && !callerIsSelf)
        {
            return Results.Json(
                new { error = "Hanya Admin utama yang bisa mengubah nama akun lain.", code = "WP-AUTH-011" },
                statusCode: 403);
        }

        if (_accounts.GetAccount(oldNormalized) is null)
        {
            return Results.Json(new { error = $"Akun '{oldNormalized}' tidak ditemukan.", code = "WP-AUTH-011" }, statusCode: 404);
        }

        if (!string.Equals(newNormalized, oldNormalized, StringComparison.Ordinal)
            && _accounts.GetAccount(newNormalized) is not null)
        {
            return Results.Json(new { error = $"Akun '{newNormalized}' sudah ada.", code = "WP-AUTH-011" }, statusCode: 409);
        }

        try
        {
            var renamed = _accounts.RenameAccount(oldNormalized, newNormalized);
            var actor = AuditLog.Actor(_auth, request);
            var sessionToken = request.Cookies[AdminAuthService.CookieName];
            _auth.TryGetSessionUsername(sessionToken, out var sessionUsername);
            var self = !string.IsNullOrEmpty(sessionUsername)
                && string.Equals(sessionUsername, oldNormalized, StringComparison.OrdinalIgnoreCase);
            _auth.RevokeSessionsForUser(oldNormalized);
            _sqlite.AddAuditEntry(actor, $"mengubah nama akun {oldNormalized} menjadi {renamed.Username}");
            _logger.LogInformation("Nama akun admin diubah '{Old}' menjadi '{New}' oleh '{Actor}' (WP-AUTH-011)", oldNormalized, renamed.Username, actor);
            return Results.Ok(new { ok = true, username = renamed.Username, old_username = oldNormalized, requires_relogin = self });
        }
        catch (ArgumentException ex)
        {
            return BadAccount(ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            // Balapan dengan hapus/rename lain sesudah pre-check di atas:
            // sumber hilang → 404, selebihnya konflik nama → 409.
            if (_accounts.GetAccount(oldNormalized) is null)
            {
                return Results.Json(new { error = ex.Message, code = "WP-AUTH-011" }, statusCode: 404);
            }

            return Results.Json(new { error = ex.Message, code = "WP-AUTH-011" }, statusCode: 409);
        }
    }

    /// <summary>
    /// Reset kata sandi akun LAIN oleh Admin utama (Settings) — tanpa kata
    /// sandi lama, karena admin sudah terautentikasi lewat sesi. HANYA
    /// Admin utama yang boleh memanggil:
    /// sesi legacy (tanpa username) dan admin biasa → 403 WP-AUTH-011.
    /// Akun sendiri TIDAK bisa direset lewat sini (pakai change-password
    /// yang butuh kata sandi lama). Sesi akun target dicabut; dicatat di
    /// Catatan perubahan.
    /// </summary>
    public async Task<IResult> ResetPasswordAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        string? username;
        string? newPassword;
        try
        {
            using var reader = new StreamReader(request.Body);
            var body = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return BadAccount("Body JSON harus berupa object.");
            }

            username = GetString(doc.RootElement, "username");
            newPassword = GetString(doc.RootElement, "new_password");
        }
        catch (JsonException)
        {
            return BadAccount("Body JSON tidak valid.");
        }

        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(newPassword))
        {
            return BadAccount("Field 'username' dan 'new_password' wajib diisi.");
        }

        var normalized = AdminAccountService.NormalizeUsername(username);
        var sessionToken = request.Cookies[AdminAuthService.CookieName];
        _auth.TryGetSessionUsername(sessionToken, out var sessionUsername);
        if (!string.IsNullOrEmpty(sessionUsername)
            && string.Equals(sessionUsername, normalized, StringComparison.Ordinal))
        {
            return BadAccount("Ganti kata sandi akun sendiri lewat 'Ganti kata sandi' (butuh kata sandi saat ini).");
        }

        // Hanya Admin utama yang boleh mereset kata sandi akun lain
        // Sesi legacy (tanpa username) dan
        // admin biasa → 403. Pemeriksaan diri di atas tetap didahulukan
        // supaya pesan pengarah ke change-password tidak berubah.
        if (string.IsNullOrEmpty(sessionUsername))
        {
            return Results.Json(
                new { error = "Sesi legacy tidak bisa mereset kata sandi akun lain.", code = "WP-AUTH-011" },
                statusCode: 403);
        }

        var caller = _accounts.GetAccount(sessionUsername);
        if (caller is null || !caller.IsMainAdmin)
        {
            return Results.Json(
                new { error = "Hanya Admin utama yang bisa mereset kata sandi akun lain.", code = "WP-AUTH-011" },
                statusCode: 403);
        }

        try
        {
            _accounts.ResetAccountPassword(normalized, newPassword);
        }
        catch (ArgumentException ex)
        {
            return BadAccount(ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return Results.Json(new { error = ex.Message, code = "WP-AUTH-011" }, statusCode: 404);
        }

        _auth.RevokeSessionsForUser(normalized);
        var actor = AuditLog.Actor(_auth, request);
        _sqlite.AddAuditEntry(actor, $"mereset kata sandi akun {normalized}");
        _logger.LogInformation("Kata sandi akun admin '{Username}' direset oleh '{Actor}' (WP-AUTH-011)", normalized, actor);
        return Results.Ok(new { ok = true, username = normalized });
    }

    // ================= Token pendaftaran (M-O7, Fase 2.4) =================

    public IResult ListTokens()
    {
        // Nama PC terdaftar (pairing berhasil) — hanya yang client-nya
        // masih terdaftar; nama yang tokennya sudah dicabut hilang dari
        // daftar ini. Dipakai panel Settings untuk menampilkan nama dan
        // mengusulkan nama PC berikutnya yang belum dipakai.
        var names = _names.ListNames()
            .Where(kv => _tokenStore.IsKnownClient(kv.Value))
            .Select(kv => new { pc_name = kv.Key, client_id = kv.Value });
        return Results.Ok(new { clients = _tokenStore.ListClientIds(), names });
    }

    public async Task<IResult> RotateTokenAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        var clientId = await ReadClientIdAsync(request, cancellationToken).ConfigureAwait(false);
        if (clientId is null)
        {
            return BadToken("Field 'client_id' wajib diisi.");
        }

        try
        {
            // Token baru dikembalikan SEKALI di respons ini — admin harus
            // menyalinnya sekarang; server tidak menyimpannya dalam bentuk
            // plaintext di mana pun.
            var token = _tokenStore.Rotate(clientId);
            return Results.Ok(new { client_id = clientId, token });
        }
        catch (InvalidOperationException ex)
        {
            return Results.Json(new { error = ex.Message, code = "WP-UPL-019" }, statusCode: 404);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // tokens.json tidak bisa ditulis (mis. mount read-only, atau
            // direktori /app tidak bisa ditulis user container — Fase 3.2)
            // — gagal eksplisit, bukan setengah jalan (WP-UPL-019).
            _logger.LogError(ex, "Rotasi token client '{ClientId}' gagal: tokens.json tidak bisa ditulis", clientId);
            return Results.Json(
                new { error = "Token tidak bisa dirotasi: file token server tidak bisa ditulis.", code = "WP-UPL-019" },
                statusCode: 500);
        }
    }

    public async Task<IResult> IssueTokenAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        // client_id opsional: kosong/tidak ada/body bukan JSON → server
        // membangkitkan GUID baru (format yang sama dengan prosedur manual).
        var clientId = await ReadClientIdAsync(request, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(clientId))
        {
            clientId = Guid.NewGuid().ToString("D");
        }
        else
        {
            clientId = clientId.Trim();
        }

        try
        {
            // Token baru dikembalikan SEKALI di respons ini — sama seperti
            // rotasi: admin harus menyalinnya sekarang.
            var token = _tokenStore.Register(clientId);
            return Results.Json(
                new { client_id = clientId, token },
                statusCode: 201);
        }
        catch (InvalidOperationException ex)
        {
            // Sudah terdaftar — rotasi adalah jalurnya (WP-UPL-019).
            return Results.Json(new { error = ex.Message, code = "WP-UPL-019" }, statusCode: 409);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Gagal tulis bisa berupa IOException (mis. mount read-only)
            // atau UnauthorizedAccessException (direktori /app tidak bisa
            // ditulis user container — Fase 3.2): gagal eksplisit dengan
            // kode, bukan exception tak tertangani (WP-UPL-019).
            _logger.LogError(ex, "Penerbitan token client '{ClientId}' gagal: tokens.json tidak bisa ditulis", clientId);
            return Results.Json(
                new { error = "Token tidak bisa diterbitkan: file token server tidak bisa ditulis.", code = "WP-UPL-019" },
                statusCode: 500);
        }
    }

    public async Task<IResult> RevokeTokenAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        var clientId = await ReadClientIdAsync(request, cancellationToken).ConfigureAwait(false);
        if (clientId is null)
        {
            return BadToken("Field 'client_id' wajib diisi.");
        }

        try
        {
            if (!_tokenStore.Revoke(clientId))
            {
                return Results.Json(new { error = $"Client '{clientId}' tidak dikenal (belum terdaftar).", code = "WP-UPL-019" }, statusCode: 404);
            }

            return Results.Ok(new { ok = true, client_id = clientId });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Pencabutan token client '{ClientId}' gagal: tokens.json tidak bisa ditulis", clientId);
            return Results.Json(
                new { error = "Token tidak bisa dicabut: file token server tidak bisa ditulis.", code = "WP-UPL-019" },
                statusCode: 500);
        }
    }

    public IResult ReloadTokens()
    {
        try
        {
            _tokenStore.Reload();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or IOException)
        {
            // tokens.json korup (WP-DB-001) — laporkan, jangan crash.
            _logger.LogError(ex, "Reload tokens.json gagal (WP-UPL-018)");
            return Results.Json(
                new { error = "tokens.json tidak bisa dibaca (file korup?).", code = "WP-DB-001" },
                statusCode: 500);
        }

        var count = _tokenStore.ListClientIds().Count;
        _logger.LogInformation("tokens.json di-reload: {Count} client terdaftar (WP-UPL-018)", count);
        return Results.Ok(new { ok = true, clients = count });
    }

    // ================= Hapus koneksi PC =================

    /// <summary>
    /// Hapus koneksi/registrasi satu PC — POST /admin/clients/delete
    /// {clientId, name}. Name wajib sama persis dengan nama yang tampil di
    /// Daftar PC (case sensitive, lihat EffectivePcName); tidak cocok → 400
    /// dan TIDAK ADA yang dihapus. Client tidak dikenal → 404.
    /// Bila lolos: token dicabut, alias + baris aktivitas + last_seen +
    /// discovered + live_config + versi agent + JSONL + nama pairing
    /// dihapus, lalu dicatat di audit_log. Tidak menyentuh akun admin,
    /// app_rules, productivity_settings, audit_log, atau data PC lain.
    /// Penghapusan tidak atomik antar-store (SQLite + berkas): token
    /// dicabut dulu supaya PC langsung tidak bisa ingest lagi, audit
    /// dicatat terakhir hanya bila semua langkah berhasil.
    /// </summary>
    public async Task<IResult> DeleteClientAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        string? clientId;
        string? name;
        try
        {
            using var reader = new StreamReader(request.Body);
            var body = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return BadClient("Body JSON harus berupa object.");
            }

            // clientId camelCase (spesifikasi) atau client_id snake_case
            // (pola endpoint token) — keduanya diterima.
            clientId = GetString(doc.RootElement, "clientId") ?? GetString(doc.RootElement, "client_id");
            name = GetString(doc.RootElement, "name");
        }
        catch (JsonException)
        {
            return BadClient("Body JSON tidak valid.");
        }

        if (string.IsNullOrWhiteSpace(clientId))
        {
            return BadClient("Field 'clientId' wajib diisi.");
        }
        if (string.IsNullOrEmpty(name))
        {
            return BadClient("Field 'name' wajib diisi.");
        }

        if (!_sqlite.ClientExists(clientId))
        {
            return Results.Json(new { error = $"Client '{clientId}' tidak dikenal.", code = "WP-CLT-001" }, statusCode: 404);
        }

        var effectiveName = EffectivePcName(
            clientId,
            _sqlite.GetDisplayName(clientId),
            _sqlite.GetDiscoveredHostname(clientId));
        if (!string.Equals(name, effectiveName, StringComparison.Ordinal))
        {
            return BadClient("Nama PC tidak cocok. Ketik nama PC persis seperti yang tampil di Daftar PC.");
        }

        try
        {
            _tokenStore.Revoke(clientId);
            _sqlite.DeleteDisplayName(clientId);
            _sqlite.DeleteClientActivityLines(clientId);
            _sqlite.DeleteClientLastSeen(clientId);
            _sqlite.DeleteDiscoveredClient(clientId);
            _sqlite.DeleteLiveConfig(clientId);
            _sqlite.DeleteAgentVersion(clientId);
            _jsonl.DeleteClientJsonl(clientId);
            _names.UnregisterByClientId(clientId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Token/pairing/JSONL gagal tulis — sebagian data mungkin sudah
            // terhapus; jangan catat sebagai berhasil (WP-CLT-001).
            _logger.LogError(ex, "Hapus PC '{ClientId}' gagal di tengah jalan", clientId);
            return Results.Json(
                new { error = "PC tidak bisa dihapus: penyimpanan server tidak bisa ditulis.", code = "WP-CLT-001" },
                statusCode: 500);
        }

        var actor = AuditLog.Actor(_auth, request);
        _sqlite.AddAuditEntry(actor, $"menghapus PC {effectiveName} ({clientId})");
        _logger.LogInformation("PC '{Name}' ({ClientId}) dihapus oleh '{Actor}' (WP-CLT-001)", effectiveName, clientId, actor);
        return Results.Ok(new { ok = true, client_id = clientId, name = effectiveName });
    }

    /// <summary>
    /// Nama yang tampil di Daftar PC untuk client ini — SAMA dengan aturan
    /// frontend (category.js displayNameOf, revisi layout 2026-12-28 butir 7):
    /// alias (display_name, di-trim) bila ada; bila tidak, hostname discovery
    /// bila ada dan bukan hostname sintetis (8 karakter pertama client_id);
    /// bila tidak ada nama sama sekali, "PC belum bernama". Dipakai sebagai
    /// pembanding konfirmasi hapus (case sensitive, tanpa normalisasi).
    /// CATATAN: ini BUKAN aturan RenameEndpoints (yang masih memakai fallback
    /// 8 karakter pertama client_id) — aturan itu mendahului revisi layout
    /// dan belum diselaraskan; jangan pakai untuk pembanding hapus.
    /// </summary>
    internal static string EffectivePcName(string clientId, string? displayName, string? hostname)
    {
        if (!string.IsNullOrWhiteSpace(displayName))
        {
            return displayName.Trim();
        }

        if (!string.IsNullOrWhiteSpace(hostname)
            && !IsSyntheticHostname(hostname, clientId))
        {
            return hostname;
        }

        return "PC belum bernama";
    }

    /// <summary>Hostname sintetis = 8 karakter pertama client_id (default
    /// merge frontend saat PC belum ditemukan discovery) — bukan nama.</summary>
    internal static bool IsSyntheticHostname(string hostname, string clientId)
    {
        return clientId.Length >= 8
            && string.Equals(hostname, clientId[..8], StringComparison.Ordinal);
    }

    // ================= Helper =================

    private static IResult BadAccount(string message)
    {
        return Results.Json(new { error = message, code = "WP-AUTH-011" }, statusCode: 400);
    }

    private static IResult BadClient(string message)
    {
        return Results.Json(new { error = message, code = "WP-CLT-001" }, statusCode: 400);
    }

    private static IResult BadToken(string message)
    {
        return Results.Json(new { error = message, code = "WP-UPL-019" }, statusCode: 400);
    }

    private static string? GetString(JsonElement root, string property)
    {
        return root.TryGetProperty(property, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;
    }

    private static async Task<string?> ReadClientIdAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        try
        {
            using var reader = new StreamReader(request.Body);
            var body = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var clientId = GetString(doc.RootElement, "client_id");
            return string.IsNullOrWhiteSpace(clientId) ? null : clientId;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
