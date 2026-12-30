using System.Text.Json;
using System.Text.Json.Nodes;

namespace WorkPulse.Service.Uploader;

/// <summary>
/// Enrollment client: menulis token terproteksi + mengaktifkan uploader
/// di appsettings.json. Dijalankan admin sekali saat instalasi:
/// WorkPulseService.exe enroll --server-url ... --client-id ... --token ...
/// </summary>
public sealed record EnrollRequest(
    string ServerBaseUrl,
    string ClientId,
    string Token,
    string AuthDirectory,
    string AppsettingsPath);

public static class UploaderEnrollment
{
    public const string TokenFileName = "token.dat";

    public static void Enroll(EnrollRequest request, ITokenProtector protector)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(protector);
        if (!Uri.TryCreate(request.ServerBaseUrl, UriKind.Absolute, out var baseUri)
            || (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("ServerBaseUrl harus URL http(s) absolut.", nameof(request));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(request.ClientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Token);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.AuthDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.AppsettingsPath);

        // 1. Token terproteksi.
        var tokenStore = new FileTokenStore(Path.Combine(request.AuthDirectory, TokenFileName), protector);
        tokenStore.WriteToken(request.Token);

        // 2. Aktifkan uploader di appsettings (kunci lain dipertahankan).
        var node = JsonNode.Parse(File.ReadAllText(request.AppsettingsPath)) as JsonObject
            ?? throw new InvalidOperationException("appsettings.json bukan objek JSON.");
        var uploader = node["Uploader"] as JsonObject ?? new JsonObject();
        uploader["Enabled"] = true;
        uploader["ServerBaseUrl"] = request.ServerBaseUrl.TrimEnd('/');
        uploader["ClientId"] = request.ClientId;
        uploader["TokenFile"] = Path.Combine(request.AuthDirectory, TokenFileName);
        node["Uploader"] = uploader;

        var text = node.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(request.AppsettingsPath, text + Environment.NewLine);

        // 3. Selaraskan identitas discovery dengan client_id enrollment —
        // hanya kalau client_id berupa GUID (server discovery hanya menerima
        // GUID). Kalau bukan GUID, discovery tetap memakai id buatannya sendiri
        // dan server akan melihat dua identitas untuk PC ini.
        if (Guid.TryParse(request.ClientId, out _))
        {
            var discoveryIdentity = (node["Discovery"] as JsonObject)?["IdentityFile"]?.GetValue<string>();
            new ClientIdentityStore(string.IsNullOrWhiteSpace(discoveryIdentity)
                ? ClientIdentityStore.DefaultIdentityFile
                : discoveryIdentity).Set(request.ClientId);
        }
    }
}
