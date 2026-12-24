using System.Text.Json;

namespace WorkPulse.Service.Uploader;

/// <summary>
/// Datagram pengumuman discovery (UDP broadcast, JSON snake_case).
/// Format ini dipakai client (pengirim) dan server (pendengar) — keduanya
/// punya salinan parser sendiri; ubah keduanya kalau format berubah.
/// Vektor uji yang sama ada di DiscoveryTests kedua sisi.
/// </summary>
public sealed record DiscoveryAnnouncement(
    int ProtocolVersion,
    string ClientId,
    string Hostname,
    string Version,
    bool UploaderEnabled)
{
    /// <summary>Ukuran datagram maksimum yang diterima (byte).</summary>
    public const int MaxDatagramBytes = 2048;

    public string ToJson() => JsonSerializer.Serialize(new
    {
        protocol_version = ProtocolVersion,
        client_id = ClientId,
        hostname = Hostname,
        version = Version,
        uploader_enabled = UploaderEnabled,
    });

    /// <summary>
    /// Mengurai datagram. Mengembalikan false (tanpa throw) untuk datagram
    /// yang bukan pengumuman WorkPulse yang valid — datagram asing di LAN
    /// diabaikan, bukan error.
    /// </summary>
    public static bool TryParse(byte[] datagram, out DiscoveryAnnouncement? announcement)
    {
        announcement = null;
        if (datagram is null || datagram.Length == 0 || datagram.Length > MaxDatagramBytes)
        {
            return false;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(datagram);
        }
        catch
        {
            return false;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!root.TryGetProperty("protocol_version", out var versionElement)
                || versionElement.ValueKind != JsonValueKind.Number
                || !versionElement.TryGetInt32(out var protocolVersion)
                || protocolVersion != 1)
            {
                return false;
            }

            if (!root.TryGetProperty("client_id", out var idElement)
                || idElement.ValueKind != JsonValueKind.String
                || !Guid.TryParse(idElement.GetString(), out _))
            {
                return false;
            }

            if (!root.TryGetProperty("hostname", out var hostElement)
                || hostElement.ValueKind != JsonValueKind.String
                || !IsCleanText(hostElement.GetString(), 64))
            {
                return false;
            }

            if (!root.TryGetProperty("version", out var versionTextElement)
                || versionTextElement.ValueKind != JsonValueKind.String
                || !IsCleanText(versionTextElement.GetString(), 32))
            {
                return false;
            }

            if (!root.TryGetProperty("uploader_enabled", out var uploaderElement)
                || (uploaderElement.ValueKind != JsonValueKind.True
                    && uploaderElement.ValueKind != JsonValueKind.False))
            {
                return false;
            }

            announcement = new DiscoveryAnnouncement(
                protocolVersion,
                idElement.GetString()!,
                hostElement.GetString()!,
                versionTextElement.GetString()!,
                uploaderElement.GetBoolean());
            return true;
        }
    }

    private static bool IsCleanText(string? text, int maxLength) =>
        !string.IsNullOrWhiteSpace(text)
        && text.Length <= maxLength
        && text.All(c => !char.IsControl(c));
}
