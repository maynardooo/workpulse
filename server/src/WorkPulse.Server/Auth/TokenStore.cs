using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace WorkPulse.Server.Auth;

/// <summary>
/// Membaca dan memvalidasi token klien dari file tokens.json.
/// File berisi mapping client_id → SHA256-hex hash dari token.
/// Server tidak pernah menyimpan token aslinya, hanya hash-nya.
///
/// Rotasi + pencabutan (M-O7, Fase 2.4; WP-UPL-019): token baru diterbitkan
/// lewat <see cref="Rotate"/> (token lama langsung tidak berlaku), token
/// dicabut lewat <see cref="Revoke"/>; keduanya menulis tokens.json secara
/// atomik (file sementara + ganti nama) lalu memperbarui peta in-memory.
/// <see cref="Register"/> (Fase 3.2) menerbitkan token untuk client BARU
/// (duplikat ditolak); <see cref="Reload"/> membaca ulang file dari disk —
/// token yang ditambah manual tidak lagi butuh restart server (WP-UPL-018).
///
/// Catatan deploy: tokens.json HARUS di-mount read-write agar rotasi bisa
/// menulis (docs/tutorials/install-server.md). Bila tulis gagal, rotasi/pencabutan dijawab
/// gagal — tidak ada keadaan "token baru di memori tapi tidak di file".
/// </summary>
public sealed class TokenStore
{
    private readonly string _tokensFilePath;
    private readonly ILogger<TokenStore> _logger;
    private readonly object _writeLock = new();
    private volatile Dictionary<string, string> _hashes = new(StringComparer.Ordinal);

    public TokenStore(string tokensFilePath)
        : this(tokensFilePath, null)
    {
    }

    public TokenStore(string tokensFilePath, ILogger<TokenStore>? logger)
    {
        _tokensFilePath = tokensFilePath;
        _logger = logger ?? NullLogger<TokenStore>.Instance;
        Load();
    }

    /// <summary>
    /// Memeriksa apakah token cocok dengan hash yang disimpan untuk client_id.
    /// Menggunakan FixedTimeEquals untuk mencegah timing attack.
    /// </summary>
    public bool TryValidate(string clientId, string? token, out bool isValid)
    {
        isValid = false;

        if (string.IsNullOrEmpty(token))
            return false;

        // Salin referensi sekali: Rotate/Revoke/Reload menukar _hashes
        // secara atomik, jadi baca di sini tidak pernah melihat peta
        // setengah jadi.
        var hashes = _hashes;
        if (!hashes.TryGetValue(clientId, out var storedHash))
            return false; // client_id tidak dikenal

        var tokenBytes = System.Text.Encoding.UTF8.GetBytes(token);
        var hashBytes = SHA256.HashData(tokenBytes);
        var hashHex = Convert.ToHexString(hashBytes).ToLowerInvariant();

        isValid = CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.UTF8.GetBytes(hashHex),
            System.Text.Encoding.UTF8.GetBytes(storedHash));
        return true;
    }

    /// <summary>
    /// Memeriksa apakah client_id dikenal (terdaftar dalam tokens.json).
    /// </summary>
    public bool IsKnownClient(string clientId) => _hashes.ContainsKey(clientId);

    /// <summary>
    /// Daftar semua client_id terdaftar (tanpa hash/token), terurut.
    /// Dipakai halaman admin (GET /admin/tokens).
    /// </summary>
    public IReadOnlyList<string> ListClientIds()
    {
        var ids = _hashes.Keys.ToList();
        ids.Sort(StringComparer.Ordinal);
        return ids;
    }

    /// <summary>
    /// Baca ulang tokens.json dari disk (WP-UPL-018). Dipakai setelah file
    /// diubah manual dan oleh endpoint POST /admin/tokens/reload.
    /// Melempar bila file korup (sama seperti konstruktor — WP-DB-001).
    /// </summary>
    public void Reload()
    {
        lock (_writeLock)
        {
            Load();
        }
    }

    /// <summary>
    /// Terbitkan token baru untuk client ini dan cabut token lamanya
    /// (M-O7). Mengembalikan token BARU dalam bentuk plaintext — hanya
    /// ditampilkan SEKALI ke admin; server hanya menyimpan hash-nya.
    /// Menulis tokens.json dulu (atomik), baru menukar peta in-memory.
    /// Melempar InvalidOperationException bila client tidak dikenal atau
    /// tulis file gagal.
    /// </summary>
    public string Rotate(string clientId)
    {
        var (token, hashHex) = GenerateToken();

        lock (_writeLock)
        {
            var hashes = new Dictionary<string, string>(_hashes, StringComparer.Ordinal);
            if (!hashes.ContainsKey(clientId))
            {
                throw new InvalidOperationException($"Client '{clientId}' tidak dikenal (belum terdaftar).");
            }

            hashes[clientId] = hashHex;
            Save(hashes);
            _hashes = hashes;
        }

        _logger.LogInformation("Token client '{ClientId}' dirotasi (WP-UPL-019)", clientId);
        return token;
    }

    /// <summary>
    /// Daftarkan client BARU dan terbitkan token pertamanya (Fase 3.2).
    /// Mengembalikan token dalam bentuk plaintext — hanya ditampilkan
    /// SEKALI ke admin; server hanya menyimpan hash-nya. Menulis
    /// tokens.json dulu (atomik), baru menukar peta in-memory.
    /// Melempar InvalidOperationException bila client sudah terdaftar
    /// (jalurnya rotasi, bukan issue ulang) atau tulis file gagal
    /// (IOException).
    /// </summary>
    public string Register(string clientId)
    {
        var (token, hashHex) = GenerateToken();

        lock (_writeLock)
        {
            var hashes = new Dictionary<string, string>(_hashes, StringComparer.Ordinal);
            if (hashes.ContainsKey(clientId))
            {
                throw new InvalidOperationException($"Client '{clientId}' sudah terdaftar — pakai rotasi untuk token baru.");
            }

            hashes[clientId] = hashHex;
            Save(hashes);
            _hashes = hashes;
        }

        _logger.LogInformation("Token client '{ClientId}' diterbitkan (WP-UPL-019)", clientId);
        return token;
    }

    /// <summary>
    /// Bangkitkan token acak 32 byte + hash SHA-256 hex-nya.
    /// Dipakai Rotate dan Register (satu tempat, satu perilaku).
    /// </summary>
    private static (string Token, string HashHex) GenerateToken()
    {
        var tokenBytes = RandomNumberGenerator.GetBytes(32);
        var token = Convert.ToHexString(tokenBytes).ToLowerInvariant();
        var hashBytes = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token));
        var hashHex = Convert.ToHexString(hashBytes).ToLowerInvariant();
        return (token, hashHex);
    }

    /// <summary>
    /// Cabut token client ini (M-O7): client langsung ditolak 401 di
    /// /ingest dan /live. True bila client memang ada dan terhapus; false
    /// bila client tidak dikenal. Melempar IOException bila tulis file gagal.
    /// </summary>
    public bool Revoke(string clientId)
    {
        lock (_writeLock)
        {
            if (!_hashes.ContainsKey(clientId))
            {
                return false;
            }

            var hashes = new Dictionary<string, string>(_hashes, StringComparer.Ordinal);
            hashes.Remove(clientId);
            Save(hashes);
            _hashes = hashes;
        }

        _logger.LogInformation("Token client '{ClientId}' dicabut (WP-UPL-019)", clientId);
        return true;
    }

    /// <summary>
    /// Tulis peta hash ke tokens.json secara atomik: file sementara di
    /// direktori yang sama + ganti nama. Pemanggil sudah memegang
    /// _writeLock. Bila tulis gagal, file lama tetap utuh dan peta
    /// in-memory TIDAK diubah (pemanggil menukar _hashes sesudah Save).
    /// </summary>
    private void Save(Dictionary<string, string> hashes)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(_tokensFilePath))!;
        var tempPath = Path.Combine(dir, $".tokens.{Guid.NewGuid():N}.tmp");
        try
        {
            var json = JsonSerializer.Serialize(hashes);
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, _tokensFilePath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch (IOException)
            {
                // File sementara tertinggal: tidak fatal, akan tertimpa
                // nama acak berikutnya. Jangan gagalkan rotasi karenanya.
            }
        }
    }

    private void Load()
    {
        if (!File.Exists(_tokensFilePath))
        {
            _hashes = new Dictionary<string, string>(StringComparer.Ordinal);
            return;
        }

        var json = File.ReadAllText(_tokensFilePath);
        using var doc = JsonDocument.Parse(json);
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var property in doc.RootElement.EnumerateObject())
        {
            var value = property.Value.GetString() ?? string.Empty;
            // Nilai HARUS SHA-256 hex 64 karakter (hash token). Entri yang
            // tidak memenuhi dilewati + dicatat — satu baris rusak tidak
            // boleh mematikan semua client (bandingkan WP-DB-001).
            if (value.Length != 64 || !value.All(c => Uri.IsHexDigit(c)))
            {
                _logger.LogWarning(
                    "Entri tokens.json untuk client '{ClientId}' dilewati: hash bukan SHA-256 hex 64 karakter",
                    property.Name);
                continue;
            }

            hashes[property.Name] = value.ToLowerInvariant();
        }

        _hashes = hashes;
    }
}
