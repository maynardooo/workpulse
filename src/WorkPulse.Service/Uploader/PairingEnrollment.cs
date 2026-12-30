using System.Text;
using System.Text.Json;

namespace WorkPulse.Service.Uploader;

/// <summary>
/// Enrollment PC lewat kode pairing 6 digit: tukar kode dengan kredensial
/// panjang di server
/// (POST /pairing/verify), lalu lanjutkan enrollment biasa
/// (<see cref="UploaderEnrollment.Enroll"/> — token terproteksi +
/// aktifkan uploader + selaraskan identitas discovery).
/// Dijalankan admin sekali saat instalasi:
/// WorkPulseService.exe enroll --server-url ... --pc-name &lt;nama&gt; --code &lt;6 digit&gt;
/// Nilai kode dan token TIDAK PERNAH masuk pesan exception maupun log.
/// </summary>
public static class PairingEnrollment
{
    /// <summary>Galat pairing dengan pesan yang aman ditampilkan ke admin.</summary>
    public sealed class PairingEnrollmentException : Exception
    {
        public PairingEnrollmentException(string message)
            : base(message)
        {
        }

        public PairingEnrollmentException(string message, Exception inner)
            : base(message, inner)
        {
        }
    }

    public sealed record HasilPairing(Guid ClientId);

    /// <summary>
    /// Tukar kode pairing dengan kredensial panjang, lalu enroll.
    /// Mengembalikan id klien yang didaftarkan server.
    /// </summary>
    public static async Task<HasilPairing> EnrollWithCodeAsync(
        string serverUrl,
        string pcName,
        string code,
        string authDirectory,
        string appsettingsPath,
        ITokenProtector protector,
        HttpClient http,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(pcName);
        ArgumentNullException.ThrowIfNull(protector);
        ArgumentNullException.ThrowIfNull(http);
        if (!Uri.TryCreate(serverUrl, UriKind.Absolute, out var baseUri)
            || (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("ServerUrl harus URL http(s) absolut.", nameof(serverUrl));
        }

        if (string.IsNullOrWhiteSpace(code) || code.Trim().Length != 6 || !code.Trim().All(c => c >= '0' && c <= '9'))
        {
            throw new ArgumentException("Kode pairing harus 6 digit angka.", nameof(code));
        }

        var url = serverUrl.TrimEnd('/') + "/pairing/verify";
        var body = JsonSerializer.Serialize(new { pc_name = pcName.Trim(), code = code.Trim() });

        string responseText;
        int statusCode;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            statusCode = (int)response.StatusCode;
            responseText = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new PairingEnrollmentException(
                $"Tidak bisa menghubungi server {serverUrl.TrimEnd('/')}: {ex.Message}", ex);
        }
        catch (TaskCanceledException ex)
        {
            throw new PairingEnrollmentException(
                $"Server {serverUrl.TrimEnd('/')} tidak menjawab (batas waktu).", ex);
        }

        if (statusCode != 200)
        {
            throw new PairingEnrollmentException(PesanGagal(statusCode, responseText));
        }

        string clientIdRaw;
        string token;
        try
        {
            using var doc = JsonDocument.Parse(responseText);
            var root = doc.RootElement;
            clientIdRaw = root.TryGetProperty("client_id", out var idProp) && idProp.ValueKind == JsonValueKind.String
                ? idProp.GetString() ?? string.Empty
                : string.Empty;
            token = root.TryGetProperty("token", out var tokenProp) && tokenProp.ValueKind == JsonValueKind.String
                ? tokenProp.GetString() ?? string.Empty
                : string.Empty;
        }
        catch (JsonException ex)
        {
            throw new PairingEnrollmentException("Respons server tidak bisa dibaca (bukan JSON).", ex);
        }

        if (!Guid.TryParse(clientIdRaw, out var clientId)
            || string.IsNullOrWhiteSpace(token)
            || token.Length != 64
            || !token.All(c => Uri.IsHexDigit(c)))
        {
            throw new PairingEnrollmentException("Respons server tidak berisi kredensial yang valid.");
        }

        UploaderEnrollment.Enroll(
            new EnrollRequest(serverUrl, clientId.ToString("D"), token, authDirectory, appsettingsPath),
            protector);

        return new HasilPairing(clientId);
    }

    private static string PesanGagal(int statusCode, string responseText)
    {
        var reason = string.Empty;
        var serverError = string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(responseText);
            var root = doc.RootElement;
            if (root.TryGetProperty("reason", out var reasonProp) && reasonProp.ValueKind == JsonValueKind.String)
                reason = reasonProp.GetString() ?? string.Empty;
            if (root.TryGetProperty("error", out var errorProp) && errorProp.ValueKind == JsonValueKind.String)
                serverError = errorProp.GetString() ?? string.Empty;
        }
        catch (JsonException)
        {
            // Respons bukan JSON — pakai pesan generik di bawah.
        }

        return reason switch
        {
            "wrong_code" => "Kode salah.",
            "expired" => "Sesi pairing kedaluwarsa. Terbitkan token baru di dashboard, lalu coba lagi.",
            "not_found" => "Tidak ada sesi pairing aktif untuk PC ini. Terbitkan token baru di dashboard, lalu coba lagi.",
            "invalid" => "Permintaan pairing tidak valid.",
            _ => string.IsNullOrWhiteSpace(serverError)
                ? $"Server menolak pairing (HTTP {statusCode})."
                : $"Server menolak pairing: {serverError}",
        };
    }
}
