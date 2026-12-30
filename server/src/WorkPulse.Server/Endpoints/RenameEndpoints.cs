using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using WorkPulse.Server.Storage;

namespace WorkPulse.Server.Endpoints;

/// <summary>
/// Ganti nama tampilan (alias) client — POST /clients/{id}/rename.
///
/// Alias HANYA nama tampilan di dashboard, disimpan di SQLite
/// (tabel client_display_names). BUKAN mengganti hostname Windows di PC
/// client (itu butuh reboot dan tindakan di PC; sengaja tidak dibangun).
/// client_id tetap GUID yang sama; hostname asli tetap tersimpan di
/// discovered_clients dan tetap ditampilkan dashboard sebagai info sekunder.
///
/// Aturan:
/// - Body: { "display_name": "..." }.
/// - Trim; string kosong / hanya spasi = HAPUS alias (kembali ke hostname).
/// - Maksimal 64 karakter (lebih -> 400).
/// - client_id tidak dikenal (tidak ada di discovered_clients maupun
///   client_last_seen) -> 404.
/// - Response: client_id, display_name (null bila dihapus), effective_name
///   (nama yang dipakai dashboard: alias bila ada, bila tidak hostname,
///   bila tidak ada hostname pun 8 karakter pertama client_id — sama
///   seperti fallback dashboard di mergedClients).
/// - Auth: middleware login admin (Program.cs) yang melindungi — path
///   diawali /clients sehingga tanpa cookie -> 401 JSON, sama seperti
///   /rules. Tidak perlu cek cookie di sini.
/// </summary>
public sealed class RenameEndpoints
{
    public const int MaxDisplayNameLength = 64;

    private readonly SqliteStorage _sqlite;
    private readonly ILogger<RenameEndpoints> _logger;

    public RenameEndpoints(SqliteStorage sqlite, ILogger<RenameEndpoints>? logger = null)
    {
        _sqlite = sqlite;
        _logger = logger ?? NullLogger<RenameEndpoints>.Instance;
    }

    public async Task<IResult> RenameAsync(string clientId, HttpRequest request)
    {
        JsonElement body;
        try
        {
            body = await JsonSerializer.DeserializeAsync<JsonElement>(request.Body);
        }
        catch (JsonException ex)
        {
            return Results.BadRequest(new { error = $"Body bukan JSON yang valid: {ex.Message}" });
        }

        if (!body.TryGetProperty("display_name", out var el) || el.ValueKind != JsonValueKind.String)
        {
            return Results.BadRequest(new { error = "Field 'display_name' wajib diisi (string)." });
        }

        var name = (el.GetString() ?? "").Trim();

        if (!_sqlite.ClientExists(clientId))
        {
            return Results.NotFound(new { error = $"Client '{clientId}' tidak dikenal." });
        }

        string? displayName;
        if (name.Length == 0)
        {
            // String kosong = hapus alias, kembali ke hostname.
            _sqlite.DeleteDisplayName(clientId);
            displayName = null;
            _logger.LogInformation("Alias client dihapus: {ClientId}", clientId);
        }
        else
        {
            if (name.Length > MaxDisplayNameLength)
            {
                return Results.BadRequest(new { error = $"Nama tampilan maksimal {MaxDisplayNameLength} karakter." });
            }
            _sqlite.SetDisplayName(clientId, name);
            displayName = name;
            _logger.LogInformation("Client di-rename: {ClientId} -> {DisplayName}", clientId, displayName);
        }

        var hostname = _sqlite.GetDiscoveredHostname(clientId);
        var effective = displayName ?? hostname ?? ShortId(clientId);
        return Results.Ok(new { client_id = clientId, display_name = displayName, effective_name = effective });
    }

    /// <summary>Fallback dashboard untuk client tanpa hostname: 8 karakter pertama client_id.</summary>
    internal static string ShortId(string clientId)
        => clientId.Length <= 8 ? clientId : clientId[..8];
}
