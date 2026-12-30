using System.Text.Json;

namespace WorkPulse.Service.Uploader;

/// <summary>
/// Identitas stabil client ini (GUID), disimpan di satu berkas JSON.
/// Dibuat sekali saat pertama jalan; dipakai discovery (dan diselaraskan
/// dengan client_id dari pendaftaran — perintah enroll menimpa berkas ini dengan id
/// yang dibuat admin, supaya server hanya melihat SATU identitas per PC).
/// </summary>
public sealed class ClientIdentityStore
{
    public const string DefaultIdentityFile = @"C:\ProgramData\WorkPulse\client.json";

    private readonly string _filePath;
    private readonly object _gate = new();

    public ClientIdentityStore(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        _filePath = filePath;
    }

    /// <summary>
    /// Mengembalikan id yang tersimpan, atau membuat + menyimpan yang baru
    /// kalau berkas belum ada atau rusak. Tidak pernah throw untuk berkas
    /// rusak — identitas baru dibuat dan berkas ditulis ulang.
    /// </summary>
    public string GetOrCreate()
    {
        lock (_gate)
        {
            var existing = TryRead();
            if (existing is not null)
            {
                return existing;
            }

            var fresh = Guid.NewGuid().ToString("D");
            Write(fresh);
            return fresh;
        }
    }

    /// <summary>
    /// Menetapkan identitas ke id tertentu (dipakai saat pendaftaran).
    /// Id harus GUID yang valid.
    /// </summary>
    public void Set(string clientId)
    {
        if (!Guid.TryParse(clientId, out _))
        {
            throw new ArgumentException("ClientId harus GUID yang valid.", nameof(clientId));
        }

        lock (_gate)
        {
            Write(clientId);
        }
    }

    private string? TryRead()
    {
        try
        {
            if (!File.Exists(_filePath))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(_filePath));
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("client_id", out var idElement)
                || idElement.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var id = idElement.GetString();
            return string.IsNullOrWhiteSpace(id) || !Guid.TryParse(id, out _) ? null : id;
        }
        catch
        {
            // Berkas rusak / tidak bisa dibaca: perlakukan seperti belum ada.
            return null;
        }
    }

    private void Write(string clientId)
    {
        var dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var json = JsonSerializer.Serialize(new { client_id = clientId });
        var temp = _filePath + ".tmp";
        File.WriteAllText(temp, json);
        File.Move(temp, _filePath, overwrite: true);
    }
}
