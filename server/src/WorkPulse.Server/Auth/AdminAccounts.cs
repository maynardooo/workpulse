using System.Security.Cryptography;
using WorkPulse.Server.Storage;

namespace WorkPulse.Server.Auth;

/// <summary>
/// Satu akun admin di SQLite (tabel admin_accounts, Fase 2.3/2.9).
/// PasswordHash memakai format PBKDF2 ber-salt (lihat <see cref="PasswordHasher"/>),
/// BUKAN SHA-256 polos seperti hash env lama (M-S4).
/// IsMainAdmin: hanya satu akun yang menjadi Admin utama (Tugas B) —
/// hanya dia yang boleh menunjuk Admin utama lain, dan dia tidak bisa
/// dihapus sebelum menunjuk pengganti. FirstLogin: true hanya untuk akun
/// seed (Tugas C) sampai kata sandinya diganti.
/// </summary>
public sealed record AdminAccount(string Username, string PasswordHash, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, bool IsMainAdmin = false, bool FirstLogin = false);

/// <summary>
/// Hash kata sandi admin ber-salt: PBKDF2-HMAC-SHA256 via Rfc2898DeriveBytes
/// (BCL, tanpa dependensi eksternal baru), garam acak 32 byte, hash 32 byte.
/// Format tersimpan: "pbkdf2:{iterasi}:{garam-base64}:{hash-base64}".
/// Iterasi 600.000 mengikuti anjuran OWASP saat ini untuk PBKDF2-HMAC-SHA256;
/// login admin jarang (bukan per request), jadi biaya ~0,2-0,5 detik per
/// login dapat diterima. Salt berbeda tiap hash — dua akun dengan kata
/// sandi sama tetap punya hash berbeda.
/// </summary>
public static class PasswordHasher
{
    public const int Iterations = 600_000;
    public const int SaltBytes = 32;
    public const int HashBytes = 32;
    private const string Prefix = "pbkdf2";

    public static string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, HashBytes);
        return $"{Prefix}:{Iterations}:{Convert.ToBase64String(salt)}:{Convert.ToBase64String(hash)}";
    }

    /// <summary>True bila formatnya hash PBKDF2 ber-salt dari <see cref="Hash"/>.</summary>
    public static bool IsSaltedHashFormat(string? stored)
    {
        return stored is not null && stored.StartsWith($"{Prefix}:", StringComparison.Ordinal);
    }

    /// <summary>
    /// Verifikasi kata sandi terhadap hash PBKDF2. False untuk format apa
    /// pun yang bukan PBKDF2 (termasuk hash SHA-256 hex legacy — jalur itu
    /// ditangani AdminAuthService, bukan di sini).
    /// </summary>
    public static bool Verify(string password, string? stored)
    {
        if (string.IsNullOrEmpty(password) || string.IsNullOrEmpty(stored))
        {
            return false;
        }

        var parts = stored.Split(':');
        if (parts.Length != 4 || parts[0] != Prefix
            || !int.TryParse(parts[1], out var iterations) || iterations < 1)
        {
            return false;
        }

        byte[] salt;
        byte[] expectedHash;
        try
        {
            salt = Convert.FromBase64String(parts[2]);
            expectedHash = Convert.FromBase64String(parts[3]);
        }
        catch (FormatException)
        {
            return false;
        }

        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, expectedHash.Length);
        return CryptographicOperations.FixedTimeEquals(hash, expectedHash);
    }
}

/// <summary>
/// Akun admin persisten di SQLite + migrasi dari hash env lama (M-S4,
/// Fase 2.3/2.9).
///
/// Migrasi (PENTING — jangan membuat server live fail-closed):
/// - Login TANPA username tetap memakai hash env lama (SHA-256 hex,
///   AdminAuthService) selama flag legacy belum dimatikan. Kata sandi live
///   saat ini terus bisa login sampai admin mengganti password lewat fitur
///   baru.
/// - Ganti password dari sesi legacy: kata sandi baru disimpan sebagai akun
///   DB ber-salt (nama default "admin" bila tidak disebut), lalu flag
///   legacy dimatikan — sejak itu kata sandi lama DITOLAK dan hanya akun
///   DB yang berlaku. Pemulihan darurat (bila kata sandi baru hilang):
///   hapus kunci `admin.legacy_disabled` dari tabel productivity_settings
///   lalu restart server — login env lama hidup lagi (docs/how-to/kelola-admin.md).
/// - Akun DB dicari tanpa memperhatikan huruf besar/kecil; nama disimpan
///   huruf kecil semua.
/// </summary>
public sealed class AdminAccountService
{
    /// <summary>Kunci productivity_settings: login legacy dimatikan ("1").</summary>
    public const string LegacyDisabledKey = "admin.legacy_disabled";

    /// <summary>Env var kata sandi awal untuk seed Admin utama (Tugas C).
    /// Opsional: bila tidak diset atau kosong, dipakai
    /// <see cref="DefaultInitialPassword"/>.</summary>
    public const string InitialPasswordEnvVar = "ADMIN_INITIAL_PASSWORD";

    /// <summary>Kata sandi awal default Admin utama: dipakai bila env var
    /// tidak diset. Ditampilkan di
    /// halaman login saat first login dan wajib diganti sesudahnya.</summary>
    public const string DefaultInitialPassword = "banuawuhu";

    /// <summary>Kata sandi awal yang berlaku: env var bila diset dan tidak
    /// kosong, bila tidak kata sandi awal default.</summary>
    public static string EffectiveInitialPassword()
    {
        var env = Environment.GetEnvironmentVariable(InitialPasswordEnvVar);
        return string.IsNullOrWhiteSpace(env) ? DefaultInitialPassword : env;
    }

    /// <summary>Env var reset kata sandi Admin utama (Tugas C).</summary>
    public const string ResetPasswordEnvVar = "ADMIN_RESET_PASSWORD";

    public const int MinPasswordLength = 8;
    public const int MaxPasswordLength = 256;
    public const int MinUsernameLength = 3;
    public const int MaxUsernameLength = 64;

    private readonly SqliteStorage _storage;

    public AdminAccountService(SqliteStorage storage)
    {
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
    }

    /// <summary>Normalisasi nama akun: trim + huruf kecil (pencarian case-insensitive).</summary>
    public static string NormalizeUsername(string username) => username.Trim().ToLowerInvariant();

    /// <summary>Validasi nama akun: 3-64 karakter, huruf/angka/titik/strip/underscore.</summary>
    public static void ValidateUsername(string username)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            throw new ArgumentException("Nama akun wajib diisi.");
        }

        var normalized = NormalizeUsername(username);
        if (normalized.Length < MinUsernameLength || normalized.Length > MaxUsernameLength)
        {
            throw new ArgumentException($"Nama akun harus {MinUsernameLength}–{MaxUsernameLength} karakter.");
        }

        foreach (var c in normalized)
        {
            var ok = char.IsLetterOrDigit(c) || c is '.' or '-' or '_';
            if (!ok)
            {
                throw new ArgumentException("Nama akun hanya boleh berisi huruf, angka, titik, strip, dan underscore.");
            }
        }
    }

    /// <summary>Validasi kata sandi baru: 8-256 karakter.</summary>
    public static void ValidatePassword(string password)
    {
        if (string.IsNullOrEmpty(password) || password.Length < MinPasswordLength)
        {
            throw new ArgumentException($"Kata sandi minimal {MinPasswordLength} karakter.");
        }

        if (password.Length > MaxPasswordLength)
        {
            throw new ArgumentException($"Kata sandi maksimal {MaxPasswordLength} karakter.");
        }
    }

    public AdminAccount? GetAccount(string username)
    {
        return _storage.GetAdminAccount(NormalizeUsername(username));
    }

    /// <summary>Admin utama saat ini, atau null bila belum ada yang ditunjuk.</summary>
    public AdminAccount? GetMainAdmin() => _storage.GetMainAdmin();

    public IReadOnlyList<AdminAccount> ListAccounts() => _storage.ListAdminAccounts();

    /// <summary>Buat akun baru (hash ber-salt). Melempar bila nama sudah ada.</summary>
    public AdminAccount CreateAccount(string username, string password)
    {
        ValidateUsername(username);
        ValidatePassword(password);
        var normalized = NormalizeUsername(username);
        if (_storage.GetAdminAccount(normalized) is not null)
        {
            throw new InvalidOperationException($"Akun '{normalized}' sudah ada.");
        }

        var now = DateTimeOffset.UtcNow;
        var account = new AdminAccount(normalized, PasswordHasher.Hash(password), now, now);
        _storage.UpsertAdminAccount(account);
        return account;
    }

    /// <summary>
    /// Ganti kata sandi akun DB (dipakai sesi akun itu sendiri): kata sandi
    /// lama harus cocok, kata sandi baru disimpan ber-salt. Melempar bila
    /// akun tidak ada atau kata sandi lama salah.
    /// </summary>
    public void ChangeAccountPassword(string username, string currentPassword, string newPassword)
    {
        ValidatePassword(newPassword);
        var normalized = NormalizeUsername(username);
        var account = _storage.GetAdminAccount(normalized)
            ?? throw new InvalidOperationException($"Akun '{normalized}' tidak ditemukan.");
        if (!PasswordHasher.Verify(currentPassword, account.PasswordHash))
        {
            throw new InvalidOperationException("Kata sandi saat ini salah.");
        }

        var updated = account with { PasswordHash = PasswordHasher.Hash(newPassword), UpdatedAt = DateTimeOffset.UtcNow, FirstLogin = false };
        _storage.UpsertAdminAccount(updated);
    }

    /// <summary>
    /// Verifikasi kata sandi sebuah akun terhadap hash tersimpannya
    /// (dipakai tantangan kata sandi set-main). False bila akun tidak ada
    /// atau kata sandi salah. TIDAK mengubah apa pun.
    /// </summary>
    public bool VerifyAccountPassword(string username, string password)
    {
        var normalized = NormalizeUsername(username);
        var account = _storage.GetAdminAccount(normalized);
        return account is not null && PasswordHasher.Verify(password, account.PasswordHash);
    }

    /// <summary>
    /// Reset kata sandi akun DB lain oleh admin (dipakai Settings, tanpa
    /// kata sandi lama — admin sudah terautentikasi lewat sesi). Kata sandi
    /// baru disimpan ber-salt. Melempar bila akun tidak ada. TIDAK menyentuh
    /// flag legacy (reset bukan migrasi). Kata sandi sudah bukan default
    /// lagi — FirstLogin dimatikan (Tugas B/C).
    /// </summary>
    public void ResetAccountPassword(string username, string newPassword)
    {
        ValidatePassword(newPassword);
        var normalized = NormalizeUsername(username);
        var account = _storage.GetAdminAccount(normalized)
            ?? throw new InvalidOperationException($"Akun '{normalized}' tidak ditemukan.");
        var updated = account with { PasswordHash = PasswordHasher.Hash(newPassword), UpdatedAt = DateTimeOffset.UtcNow, FirstLogin = false };
        _storage.UpsertAdminAccount(updated);
    }

    /// <summary>
    /// Reset kata sandi Admin utama lewat env var ADMIN_RESET_PASSWORD
    /// (Tugas C, dipakai startup): kata sandi baru disimpan ber-salt dan
    /// FirstLogin DINYALAKAN lagi — admin wajib ganti kata sandi itu saat
    /// login pertama sesudah reset. Melempar bila belum ada Admin utama.
    /// </summary>
    public void ResetMainAdminPassword(string newPassword)
    {
        ValidatePassword(newPassword);
        var main = _storage.GetMainAdmin()
            ?? throw new InvalidOperationException("Belum ada Admin utama.");
        var updated = main with { PasswordHash = PasswordHasher.Hash(newPassword), UpdatedAt = DateTimeOffset.UtcNow, FirstLogin = true };
        _storage.UpsertAdminAccount(updated);
    }

    /// <summary>
    /// Hapus akun DB. Akun terakhir TIDAK boleh dihapus (InvalidOperationException)
    /// — selalu sisakan satu akun supaya admin tidak mengunci diri keluar.
    /// Admin utama juga TIDAK boleh dihapus sebelum menunjuk Admin utama
    /// lain (Tugas B). Melempar bila akun tidak ada. True bila ada baris
    /// yang dihapus.
    /// </summary>
    public bool DeleteAccount(string username)
    {
        var normalized = NormalizeUsername(username);
        var account = _storage.GetAdminAccount(normalized)
            ?? throw new InvalidOperationException($"Akun '{normalized}' tidak ditemukan.");

        if (account.IsMainAdmin)
        {
            throw new InvalidOperationException("Admin utama tidak bisa dihapus sebelum menunjuk Admin utama lain.");
        }

        if (_storage.ListAdminAccounts().Count <= 1)
        {
            throw new InvalidOperationException("Akun admin terakhir tidak bisa dihapus.");
        }

        return _storage.DeleteAdminAccount(normalized);
    }

    /// <summary>
    /// Ubah nama akun admin (rename): nama baru divalidasi seperti
    /// pembuatan akun; sumber harus ada; nama baru belum dipakai akun
    /// lain. Rename ke nama sendiri (sesudah normalisasi) adalah no-op
    /// yang mengembalikan akun apa adanya. Hash, CreatedAt, FirstLogin,
    /// dan IsMainAdmin ikut akun — penanda Admin utama pindah bersama
    /// nama karena flag tersimpan di baris yang sama. Melempar bila
    /// sumber tidak ada atau nama baru sudah dipakai
    /// (InvalidOperationException), atau nama baru tidak valid
    /// (ArgumentException).
    /// </summary>
    public AdminAccount RenameAccount(string username, string newUsername)
    {
        ValidateUsername(newUsername);
        var oldNormalized = NormalizeUsername(username);
        var newNormalized = NormalizeUsername(newUsername);
        var account = _storage.GetAdminAccount(oldNormalized)
            ?? throw new InvalidOperationException($"Akun '{oldNormalized}' tidak ditemukan.");
        if (string.Equals(newNormalized, oldNormalized, StringComparison.Ordinal))
        {
            return account;
        }

        if (_storage.GetAdminAccount(newNormalized) is not null)
        {
            throw new InvalidOperationException($"Akun '{newNormalized}' sudah ada.");
        }

        if (!_storage.RenameAdminAccount(oldNormalized, newNormalized))
        {
            throw new InvalidOperationException($"Akun '{oldNormalized}' tidak ditemukan.");
        }

        return _storage.GetAdminAccount(newNormalized)!;
    }

    /// <summary>
    /// Tunjuk akun sebagai Admin utama (Tugas B). Melempar bila akun tidak
    /// ada. Kembalikan akun yang kini menjadi Admin utama.
    /// </summary>
    public AdminAccount SetMainAdmin(string username)
    {
        var normalized = NormalizeUsername(username);
        if (_storage.GetAdminAccount(normalized) is null)
        {
            throw new InvalidOperationException($"Akun '{normalized}' tidak ditemukan.");
        }

        _storage.SetMainAdmin(normalized);
        return _storage.GetAdminAccount(normalized)!;
    }

    /// <summary>
    /// Pastikan ada Admin utama (Tugas B/C, dipakai startup): bila sudah
    /// ada, kembalikan dia; bila belum ada dan ada akun "admin", tunjuk
    /// "admin" jadi Admin utama (akun seed fresh install-lah yang menjadi
    /// Admin utama); bila belum ada dan tidak
    /// ada akun "admin", kembalikan null — akun lain TIDAK PERNAH diangkat
    /// jadi Admin utama secara diam-diam. Null juga bila belum ada akun.
    /// </summary>
    public AdminAccount? EnsureMainAdmin()
    {
        var existing = _storage.GetMainAdmin();
        if (existing is not null)
        {
            return existing;
        }

        var admin = _storage.GetAdminAccount("admin");
        if (admin is null)
        {
            return null;
        }

        _storage.SetMainAdmin(admin.Username);
        return _storage.GetAdminAccount(admin.Username)!;
    }

    /// <summary>
    /// Seed Admin utama untuk fresh install (Tugas C): bila belum ada akun
    /// SAMA SEKALI, buat akun "admin" dengan kata sandi awal yang berlaku
    /// (parameter bila tidak kosong, bila tidak kata sandi awal default),
    /// hash PBKDF2, IsMainAdmin=true, FirstLogin=true. Kembalikan akun yang
    /// dibuat, atau null bila tidak seed (sudah ada akun). Idempotent.
    /// TIDAK menonaktifkan login legacy — migrasi legacy tetap lewat jalur
    /// yang sudah ada. Kata sandi awal divalidasi panjangnya seperti kata
    /// sandi lain (terlalu pendek → ArgumentException, startup gagal
    /// lantang daripada membuat Admin utama dengan kata sandi lemah).
    /// </summary>
    public AdminAccount? SeedMainAdminIfNeeded(string? initialPassword)
    {
        if (_storage.ListAdminAccounts().Count > 0)
        {
            return null;
        }

        var password = string.IsNullOrWhiteSpace(initialPassword) ? DefaultInitialPassword : initialPassword;
        ValidatePassword(password);
        var now = DateTimeOffset.UtcNow;
        var account = new AdminAccount("admin", PasswordHasher.Hash(password), now, now, IsMainAdmin: true, FirstLogin: true);
        _storage.UpsertAdminAccount(account);
        return account;
    }

    /// <summary>
    /// Migrasi dari login legacy (dipakai sesi tanpa username): buat/timpa
    /// akun DB dengan kata sandi baru, lalu matikan login legacy.
    /// Kata sandi env lama TIDAK disimpan di mana pun di sini. Akun BARU
    /// hasil migrasi menjadi Admin utama bila belum ada Admin utama di
    /// database (migrasi dari legacy: akun seed "admin" adalah Admin
    /// utama); akun yang sudah ada mempertahankan flag Admin utama-nya.
    /// </summary>
    public AdminAccount MigrateLegacyPassword(string username, string newPassword)
    {
        ValidateUsername(username);
        ValidatePassword(newPassword);
        var normalized = NormalizeUsername(username);
        var now = DateTimeOffset.UtcNow;
        var existing = _storage.GetAdminAccount(normalized);
        var isMainAdmin = existing is not null
            ? existing.IsMainAdmin
            : _storage.GetMainAdmin() is null;
        var account = new AdminAccount(
            normalized,
            PasswordHasher.Hash(newPassword),
            existing?.CreatedAt ?? now,
            now,
            IsMainAdmin: isMainAdmin,
            FirstLogin: false);
        _storage.UpsertAdminAccount(account);
        DisableLegacyLogin();
        return account;
    }

    /// <summary>True bila login via hash env sudah dimatikan (sesudah migrasi).</summary>
    public bool IsLegacyLoginDisabled()
    {
        return _storage.GetProductivitySetting(LegacyDisabledKey) == "1";
    }

    /// <summary>Matikan login via hash env (persist di productivity_settings).</summary>
    public void DisableLegacyLogin()
    {
        _storage.SetProductivitySetting(LegacyDisabledKey, "1");
    }
}
