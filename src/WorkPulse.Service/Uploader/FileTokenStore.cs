using System.Text;

namespace WorkPulse.Service.Uploader;

/// <summary>
/// Penyimpan token client: berkas berisi blob terproteksi
/// (ditulis saat pendaftaran, dibaca uploader). Tidak pernah menyimpan
/// token plaintext di disk.
/// </summary>
public interface ITokenStore
{
    /// <summary>Berkas token tidak ada = null.</summary>
    string? ReadToken();

    void WriteToken(string token);
}

public sealed class FileTokenStore : ITokenStore
{
    private readonly string _path;
    private readonly ITokenProtector _protector;

    public FileTokenStore(string path, ITokenProtector protector)
    {
        _path = path ?? throw new ArgumentNullException(nameof(path));
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
    }

    public string? ReadToken()
    {
        if (!File.Exists(_path))
        {
            return null;
        }

        var protectedBytes = File.ReadAllBytes(_path);
        var plainBytes = _protector.Unprotect(protectedBytes);
        return Encoding.UTF8.GetString(plainBytes);
    }

    public void WriteToken(string token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var plainBytes = Encoding.UTF8.GetBytes(token);
        var protectedBytes = _protector.Protect(plainBytes);
        // Tulis atomik: token setengah tertulis lebih buruk daripada tidak ada.
        var tempPath = _path + ".tmp";
        File.WriteAllBytes(tempPath, protectedBytes);
        File.Move(tempPath, _path, overwrite: true);
    }
}
