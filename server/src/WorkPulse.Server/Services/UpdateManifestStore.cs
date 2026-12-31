using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace WorkPulse.Server.Services;

/// <summary>
/// Manifest update Agent (Fase 3.3, WP-UPD-007): baca + cache manifest.json
/// dari ./data/updates/ (pola TokenStore: baca disk di konstruktor, Reload()).
///
/// Manifest BELUM ADA di joey adalah keadaan normal, bukan error: Manifest
/// null sampai rilis pertama diterbitkan (endpoint menjawab 404). Manifest
/// yang ADA tapi korup/tidak valid dicatat di LoadError dan dijawab 500
/// WP-UPD-007 oleh endpoint.
///
/// Beda dengan TokenStore: konstruktor TIDAK PERNAH melempar — manifest
/// update bersifat opsional, jadi manifest korup tidak boleh menggagalkan
/// start server (beda dengan tokens.json yang fail-closed). Kegagalan load
/// hanya terlihat lewat LoadError / Reload() yang melempar.
///
/// Validasi skema minimal (Fase-3-Scoping §6.1): `version` (harus bisa
/// di-parse System.Version — pembanding memakai itu) + `agent.sha256`
/// (64 hex) + `agent.url` (tidak kosong).
/// </summary>
public sealed class UpdateManifestStore
{
    /// <summary>Paket Agent dari satu rilis (bagian "agent" manifest).</summary>
    public sealed record AgentPackage(string Version, string Url, string Sha256, long? SizeBytes);

    /// <summary>Isi manifest.json yang sudah divalidasi + JSON mentahnya
    /// (GET /client/updates/manifest mengembalikan mentahnya apa adanya).</summary>
    public sealed record UpdateManifest(
        string Version,
        string? PublishedAt,
        AgentPackage Agent,
        string? ServiceVersion,
        bool ServiceRequiresMsi,
        string? MinServiceVersion,
        string RawJson,
        long Sequence = 0,
        string Kind = "update",
        string? KeyId = null);

    private readonly string _updatesDirectory;
    private readonly string _manifestPath;
    private readonly ILogger<UpdateManifestStore> _logger;
    private readonly object _loadLock = new();
    private volatile UpdateManifest? _manifest;
    private volatile string? _loadError;

    public UpdateManifestStore(string updatesDirectory, ILogger<UpdateManifestStore>? logger = null)
    {
        _updatesDirectory = updatesDirectory ?? throw new ArgumentNullException(nameof(updatesDirectory));
        _manifestPath = Path.Combine(updatesDirectory, "manifest.json");
        _logger = logger ?? NullLogger<UpdateManifestStore>.Instance;
        Load();
    }

    /// <summary>Manifest terakhir yang berhasil dibaca; null bila belum ada
    /// manifest yang diterbitkan (keadaan normal — bukan error).</summary>
    public UpdateManifest? Manifest => _manifest;

    /// <summary>Pesan kegagalan load terakhir; null bila load terakhir
    /// berhasil (atau manifest memang belum ada). Bukan null = manifest
    /// korup/tidak valid (WP-UPD-007).</summary>
    public string? LoadError => _loadError;

    /// <summary>Versi terbaru dari manifest; null bila belum ada manifest.</summary>
    public string? LatestVersion => _manifest?.Version;

    /// <summary>Baca ulang manifest.json dari disk (pola TokenStore.Reload).
    /// Melempar InvalidDataException bila manifest ada tapi korup/tidak
    /// valid — pemanggil (POST /admin/updates/reload) menjawabnya 500
    /// WP-UPD-007. Manifest yang belum ada bukan error (tidak melempar).</summary>
    public void Reload()
    {
        lock (_loadLock)
        {
            Load();
        }

        if (_loadError is not null)
        {
            throw new InvalidDataException(_loadError);
        }
    }

    /// <summary>True bila versi manifest lebih baru dari versi client.
    /// Versi client null/kosong/tidak bisa di-parse sebagai System.Version
    /// dianggap lebih lama — client lama yang belum melapor versi tetap
    /// diberi tahu ada update (sesuai GetConfig). Versi manifest yang
    /// tidak bisa di-parse tidak pernah dianggap lebih baru (tidak bisa
    /// terjadi lewat Parse, yang memvalidasi — pengaman saja).</summary>
    public static bool IsNewerThan(string manifestVersion, string? clientVersion)
    {
        if (!Version.TryParse(manifestVersion, out var manifest))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(clientVersion)
            || !Version.TryParse(clientVersion.Trim(), out var client))
        {
            return true;
        }

        return manifest > client;
    }

    /// <summary>Jalur file paket zip untuk versi ini; null bila versi
    /// mengandung karakter yang bukan bagian dari nomor versi (cegah
    /// traversal path — versi datang dari route).</summary>
    public string? GetPackagePath(string version)
    {
        if (string.IsNullOrWhiteSpace(version)
            || version.Any(c => !(char.IsLetterOrDigit(c) || c is '.' or '-' or '_' or '+')))
        {
            return null;
        }

        var full = Path.GetFullPath(Path.Combine(_updatesDirectory, version, "WorkPulseAgent.zip"));
        var root = Path.GetFullPath(_updatesDirectory);
        if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            return null;
        }

        return full;
    }

    /// <summary>Baca + validasi manifest dari disk. TIDAK PERNAH melempar:
    /// kegagalan dicatat di LoadError (konstruktor tidak boleh menggagalkan
    /// start server — lihat komentar kelas). Manifest yang belum ada juga
    /// bukan error: Manifest tetap null.</summary>
    private void Load()
    {
        if (!File.Exists(_manifestPath))
        {
            _manifest = null;
            _loadError = null;
            return;
        }

        try
        {
            var raw = File.ReadAllText(_manifestPath);
            _manifest = Parse(raw);
            _loadError = null;
            _logger.LogInformation("Manifest update dibaca: versi {Version} (WP-UPD-007)", _manifest.Version);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            _manifest = null;
            _loadError = ex.Message;
            _logger.LogError(ex, "manifest.json tidak valid/korup (WP-UPD-007)");
        }
    }

    /// <summary>Parse + validasi skema minimal (Fase-3-Scoping §6.1):
    /// `version` + `agent.sha256` (64 hex) + `agent.url`. Field lain
    /// opsional; bila ada, tipenya ikut divalidasi. Aturan silang
    /// (WP-UPD-005, rilis v1.0.0): `min_service_version` tidak boleh di atas
    /// versi Agent yang ditawarkan. Melempar
    /// JsonException / InvalidDataException bila tidak valid.</summary>
    internal static UpdateManifest Parse(string rawJson)
    {
        using var doc = JsonDocument.Parse(rawJson);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("manifest.json harus berupa objek JSON.");
        }

        if (!root.TryGetProperty("version", out var versionProp)
            || versionProp.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(versionProp.GetString())
            || !Version.TryParse(versionProp.GetString(), out _))
        {
            throw new InvalidDataException("manifest.json: field 'version' wajib ada dan berupa nomor versi (mis. 1.0.40).");
        }

        var version = versionProp.GetString()!;

        string? publishedAt = null;
        if (root.TryGetProperty("published_at", out var publishedProp))
        {
            if (publishedProp.ValueKind != JsonValueKind.String)
            {
                throw new InvalidDataException("manifest.json: field 'published_at' harus string bila ada.");
            }

            publishedAt = publishedProp.GetString();
        }

        if (!root.TryGetProperty("agent", out var agentProp) || agentProp.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("manifest.json: objek 'agent' wajib ada.");
        }

        if (!agentProp.TryGetProperty("sha256", out var shaProp)
            || shaProp.ValueKind != JsonValueKind.String
            || shaProp.GetString() is not { Length: 64 } sha
            || !sha.All(Uri.IsHexDigit))
        {
            throw new InvalidDataException("manifest.json: 'agent.sha256' wajib ada dan berupa hex SHA-256 64 karakter.");
        }

        if (!agentProp.TryGetProperty("url", out var urlProp)
            || urlProp.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(urlProp.GetString()))
        {
            throw new InvalidDataException("manifest.json: 'agent.url' wajib ada dan tidak kosong.");
        }

        var url = urlProp.GetString()!;

        string? agentVersion = null;
        if (agentProp.TryGetProperty("version", out var agentVersionProp))
        {
            if (agentVersionProp.ValueKind != JsonValueKind.String)
            {
                throw new InvalidDataException("manifest.json: 'agent.version' harus string bila ada.");
            }

            agentVersion = agentVersionProp.GetString();
        }

        long? sizeBytes = null;
        if (agentProp.TryGetProperty("size_bytes", out var sizeProp))
        {
            if (sizeProp.ValueKind != JsonValueKind.Number || !sizeProp.TryGetInt64(out var size) || size < 0)
            {
                throw new InvalidDataException("manifest.json: 'agent.size_bytes' harus angka >= 0 bila ada.");
            }

            sizeBytes = size;
        }

        string? serviceVersion = null;
        var serviceRequiresMsi = false;
        if (root.TryGetProperty("service", out var serviceProp))
        {
            if (serviceProp.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException("manifest.json: 'service' harus objek bila ada.");
            }

            if (serviceProp.TryGetProperty("version", out var serviceVersionProp))
            {
                if (serviceVersionProp.ValueKind != JsonValueKind.String)
                {
                    throw new InvalidDataException("manifest.json: 'service.version' harus string bila ada.");
                }

                serviceVersion = serviceVersionProp.GetString();
            }

            if (serviceProp.TryGetProperty("requires_msi", out var requiresMsiProp))
            {
                if (requiresMsiProp.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    throw new InvalidDataException("manifest.json: 'service.requires_msi' harus boolean bila ada.");
                }

                serviceRequiresMsi = requiresMsiProp.GetBoolean();
            }
        }

        string? minServiceVersion = null;
        if (root.TryGetProperty("min_service_version", out var minProp))
        {
            if (minProp.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(minProp.GetString())
                || !Version.TryParse(minProp.GetString(), out _))
            {
                throw new InvalidDataException("manifest.json: 'min_service_version' harus nomor versi bila ada.");
            }

            minServiceVersion = minProp.GetString();
        }

        // WP-UPD-005 (rilis v1.0.0): min_service_version tidak boleh di atas
        // versi Agent yang ditawarkan — bila tidak, client Service menolak
        // update selamanya (ServiceVersion < minService). Versi Agent yang
        // ditawarkan adalah agent.version bila ada, bila tidak versi manifest.
        if (minServiceVersion is not null
            && Version.TryParse(minServiceVersion, out var minService)
            && Version.TryParse(agentVersion ?? version, out var offeredAgent)
            && minService > offeredAgent)
        {
            throw new InvalidDataException(
                $"manifest.json: 'min_service_version' ({minServiceVersion}) tidak boleh di atas versi Agent yang ditawarkan ({agentVersion ?? version}).");
        }

        long sequence = 0;
        if (root.TryGetProperty("sequence", out var seqProp)
            && (seqProp.ValueKind != JsonValueKind.Number || !seqProp.TryGetInt64(out sequence) || sequence < 0))
        {
            throw new InvalidDataException("manifest.json: 'sequence' harus angka >= 0 bila ada.");
        }
        var kind = root.TryGetProperty("kind", out var kindProp) ? kindProp.GetString() : "update";
        if (kind is not ("update" or "rollback"))
        {
            throw new InvalidDataException("manifest.json: 'kind' harus update/rollback bila ada.");
        }
        var keyId = root.TryGetProperty("key_id", out var keyProp) ? keyProp.GetString() : null;

        return new UpdateManifest(
            version,
            publishedAt,
            new AgentPackage(agentVersion ?? version, url, sha.ToLowerInvariant(), sizeBytes),
            serviceVersion,
            serviceRequiresMsi,
            minServiceVersion,
            rawJson,
            sequence,
            kind!,
            keyId);
    }
}
