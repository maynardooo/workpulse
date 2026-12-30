using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace WorkPulse.Server.Auth;

/// <summary>
/// Registry nama PC terdaftar (pairing berhasil): pcName → client_id.
/// Disimpan di pairing-names.json (satu file JSON, tulis atomik seperti
/// TokenStore). Dipakai endpoint pairing untuk menegakkan "nama harus unik":
/// nama dianggap terpakai hanya selama client_id-nya masih terdaftar di
/// TokenStore — bila token client dicabut, nama otomatis bebas lagi tanpa
/// perlu pembersihan terpisah. File ini TIDAK menyimpan kode pairing apa pun.
/// </summary>
public sealed class PairingNameStore
{
    private readonly string _filePath;
    private readonly ILogger<PairingNameStore> _logger;
    private readonly object _writeLock = new();
    private volatile Dictionary<string, string> _names = new(StringComparer.Ordinal);

    public PairingNameStore(string filePath)
        : this(filePath, null)
    {
    }

    public PairingNameStore(string filePath, ILogger<PairingNameStore>? logger)
    {
        _filePath = filePath;
        _logger = logger ?? NullLogger<PairingNameStore>.Instance;
        Load();
    }

    /// <summary>
    /// Semua nama terdaftar (pcName → client_id), apa adanya — pemanggil
    /// yang menyaring hanya yang client-nya masih terdaftar.
    /// </summary>
    public IReadOnlyList<KeyValuePair<string, string>> ListNames()
    {
        return _names.ToList();
    }

    /// <summary>
    /// Ambil client_id untuk nama PC ini. False bila nama belum pernah
    /// terdaftar lewat pairing yang berhasil.
    /// </summary>
    public bool TryGetClientId(string pcName, out Guid clientId)
    {
        clientId = Guid.Empty;
        if (!_names.TryGetValue(pcName, out var raw))
            return false;
        return Guid.TryParse(raw, out clientId);
    }

    /// <summary>
    /// Catat nama PC → client_id setelah pairing berhasil. Menimpa entri
    /// lama untuk nama yang sama (nama yang client lamanya dicabut bebas
    /// dipakai lagi). Menulis file dulu (atomik), baru menukar peta
    /// in-memory. Melempar IOException bila tulis file gagal.
    /// </summary>
    public void Register(string pcName, Guid clientId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pcName);

        lock (_writeLock)
        {
            var names = new Dictionary<string, string>(_names, StringComparer.Ordinal);
            names[pcName] = clientId.ToString("D");
            Save(names);
            _names = names;
        }

        _logger.LogInformation("Nama PC '{NamaPc}' terdaftar untuk client '{ClientId}'", pcName, clientId);
    }

    /// <summary>
    /// Hapus entri nama pairing (pcName → client_id) untuk client ini.
    /// Dipakai saat PC dihapus (POST /admin/clients/delete) supaya nama
    /// pairing lama tidak tertinggal dan PC dengan nama sama bisa pairing
    /// ulang sebagai PC baru.
    /// True bila ada entri yang terhapus; false bila client tidak ditemukan
    /// di peta nama. Melempar IOException bila tulis file gagal.
    /// </summary>
    public bool UnregisterByClientId(string clientId)
    {
        if (string.IsNullOrWhiteSpace(clientId))
            return false;

        var clientIdStr = clientId;

        lock (_writeLock)
        {
            if (!_names.ContainsValue(clientIdStr))
                return false;

            var names = new Dictionary<string, string>(_names, StringComparer.Ordinal);
            var keysToRemove = names
                .Where(kv => string.Equals(kv.Value, clientIdStr, StringComparison.Ordinal))
                .Select(kv => kv.Key)
                .ToList();
            if (keysToRemove.Count == 0)
                return false;

            foreach (var key in keysToRemove)
            {
                names.Remove(key);
            }

            Save(names);
            _names = names;
        }

        _logger.LogInformation("Nama pairing untuk client '{ClientId}' dihapus dari PairingNameStore", clientId);
        return true;
    }

    private void Save(Dictionary<string, string> names)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(_filePath))!;
        Directory.CreateDirectory(dir);
        var tempPath = Path.Combine(dir, $".pairing-names.{Guid.NewGuid():N}.tmp");
        try
        {
            var json = JsonSerializer.Serialize(names);
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, _filePath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch (IOException)
            {
                // File sementara tertinggal: tidak fatal.
            }
        }
    }

    private void Load()
    {
        if (!File.Exists(_filePath))
        {
            _names = new Dictionary<string, string>(StringComparer.Ordinal);
            return;
        }

        var json = File.ReadAllText(_filePath);
        using var doc = JsonDocument.Parse(json);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var property in doc.RootElement.EnumerateObject())
        {
            var value = property.Value.GetString() ?? string.Empty;
            // Nilai HARUS GUID client_id. Entri rusak dilewati + dicatat.
            if (string.IsNullOrWhiteSpace(property.Name) || !Guid.TryParse(value, out _))
            {
                _logger.LogWarning(
                    "Entri pairing-names.json untuk '{NamaPc}' dilewati: bukan GUID client_id",
                    property.Name);
                continue;
            }

            names[property.Name] = value;
        }

        _names = names;
    }
}
