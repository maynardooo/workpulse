using System.Text.Json;
using Microsoft.Extensions.Logging;
using WorkPulse.Server.Auth;
using WorkPulse.Server.Services;
using WorkPulse.Server.Storage;

namespace WorkPulse.Server.Endpoints;

/// <summary>
/// Endpoint update Agent dari server (Fase 3.3, WP-UPD-007):
/// - GET /client/updates/manifest — Bearer client; 404 bila belum ada manifest.
/// - GET /client/updates/package/{version} — Bearer client; stream zip
///   (404 bila tidak ada; Content-Length = ukuran file).
/// - POST /admin/updates/reload — sesi admin + CSRF (middleware), pola sama
///   seperti POST /admin/tokens/reload (WP-UPL-018).
///
/// Upload paket lewat dashboard (rilis v1.0.0, Agent saja — alur:
/// Unggah -&gt; Verifikasi -&gt; Update Now; server TIDAK self-update lewat
/// dashboard):
/// - POST /admin/updates/upload — multipart (file zip + version +
///   sha256 + min_service_version opsional); menyimpan staged.
/// - POST /admin/updates/verify {version} — hitung ulang SHA-256 staged;
///   tidak cocok -&gt; 400 "SHA 256 Gagal, keamanan file diragukan" (WP-UPD-008).
/// - POST /admin/updates/publish {version} — hanya bila terverifikasi;
///   pasang paket + tulis ulang manifest secara atomik.
/// - POST /admin/updates/rollback {version} — kembalikan manifest ke
///   versi yang paketnya masih tersimpan.
/// - GET /admin/updates/staged/{version} — status staged satu versi.
/// - GET /admin/updates/published — versi paket yang pernah diterbitkan.
///
/// Check-for-updates server via GHCR (rilis v1.0.0; terpisah dari cek
/// Agent, di Pengaturan):
/// - GET /admin/updates/check-server — klik admin saja; server minta
///   token anonim lalu daftar tag GHCR, bandingkan dengan versi yang
///   sedang jalan (ENV WORKPULSE_IMAGE_VERSION).
///
/// Semua POST /admin/... di balik sesi admin + CSRF (middleware) dan
/// dicatat di audit log (siapa mengunggah/memverifikasi/menerbitkan
/// versi berapa).
///
/// Dua GET client dibebaskan dari cookie admin oleh AdminAuthMiddleware
/// (IsClientAuthenticated), seperti /ingest dan POST /live; otorisasi Bearer
/// diperiksa di handler ini (TokenStore). GET bukan POST, jadi tidak masuk
/// hitungan rate limit ingest/live (ClientRateLimitMiddleware hanya POST).
/// </summary>
public sealed class UpdateEndpoints
{
    private readonly TokenStore _tokenStore;
    private readonly UpdateManifestStore _manifestStore;
    private readonly AgentUpdateUploadService _uploadService;
    private readonly GhcrUpdateChecker _updateChecker;
    private readonly AdminAuthService _auth;
    private readonly AdminAccountService _accounts;
    private readonly SqliteStorage _sqlite;
    private readonly ILogger<UpdateEndpoints> _logger;

    public UpdateEndpoints(
        TokenStore tokenStore,
        UpdateManifestStore manifestStore,
        AgentUpdateUploadService uploadService,
        GhcrUpdateChecker updateChecker,
        AdminAuthService auth,
        AdminAccountService accounts,
        SqliteStorage sqlite,
        ILogger<UpdateEndpoints> logger)
    {
        _tokenStore = tokenStore ?? throw new ArgumentNullException(nameof(tokenStore));
        _manifestStore = manifestStore ?? throw new ArgumentNullException(nameof(manifestStore));
        _uploadService = uploadService ?? throw new ArgumentNullException(nameof(uploadService));
        _updateChecker = updateChecker ?? throw new ArgumentNullException(nameof(updateChecker));
        _auth = auth ?? throw new ArgumentNullException(nameof(auth));
        _accounts = accounts ?? throw new ArgumentNullException(nameof(accounts));
        _sqlite = sqlite ?? throw new ArgumentNullException(nameof(sqlite));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>Kembalikan manifest.json apa adanya (404 bila belum ada
    /// manifest yang diterbitkan; 500 WP-UPD-007 bila manifest korup).</summary>
    public IResult GetManifest(HttpRequest request)
    {
        if (!IsAuthorized(request))
        {
            // WP-UPL-001: token client tidak valid / belum enroll.
            return Results.Json(new { error = "Unauthorized", code = "WP-UPL-001" }, statusCode: 401);
        }

        if (_manifestStore.LoadError is not null)
        {
            return Results.Json(new { error = "manifest.json tidak bisa dibaca (file korup?).", code = "WP-UPD-007" }, statusCode: 500);
        }

        var manifest = _manifestStore.Manifest;
        if (manifest is null)
        {
            return Results.NotFound(new { error = "Belum ada update yang diterbitkan." });
        }

        return Results.Content(manifest.RawJson, "application/json");
    }

    /// <summary>Stream file WorkPulseAgent.zip untuk versi itu (404 bila
    /// tidak ada; Content-Length = ukuran file, dari PhysicalFileResult).</summary>
    public IResult GetPackage(string version, HttpRequest request)
    {
        if (!IsAuthorized(request))
        {
            // WP-UPL-001: token client tidak valid / belum enroll.
            return Results.Json(new { error = "Unauthorized", code = "WP-UPL-001" }, statusCode: 401);
        }

        var path = _manifestStore.GetPackagePath(version);
        if (path is null || !File.Exists(path))
        {
            return Results.NotFound(new { error = $"Paket update versi '{version}' tidak ada." });
        }

        return Results.File(path, "application/zip", $"WorkPulseAgent-{version}.zip");
    }

    /// <summary>Baca ulang manifest.json dari disk (pola ReloadTokens).
    /// 500 WP-UPD-007 bila manifest korup.</summary>
    public IResult ReloadManifest()
    {
        try
        {
            _manifestStore.Reload();
        }
        catch (InvalidDataException ex)
        {
            _logger.LogError(ex, "Reload manifest.json gagal (WP-UPD-007)");
            return Results.Json(
                new { error = "manifest.json tidak bisa dibaca (file korup?).", code = "WP-UPD-007" },
                statusCode: 500);
        }

        var manifest = _manifestStore.Manifest;
        _logger.LogInformation(
            "manifest.json di-reload: {Version} (WP-UPD-007)",
            manifest?.Version ?? "(belum ada manifest)");
        return Results.Ok(new { ok = true, version = manifest?.Version });
    }

    // ================= Upload paket Agent lewat dashboard =================

    /// <summary>
    /// Unggah paket Agent (multipart/form-data: file zip + version +
    /// sha256 + min_service_version opsional). File disimpan sebagai staged
    /// (belum aktif); hash dihitung saat streaming. Bila hash tidak cocok
    /// dengan yang diharapkan, unggah tetap berhasil — penolakan terjadi
    /// di Verify (alur Unggah -&gt; Verifikasi -&gt; Update Now).
    /// </summary>
    public async Task<IResult> UploadAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        // Paket Agent ~37 MB, di atas batas body bawaan Kestrel (30 MB).
        // Naikkan hanya untuk request ini; batas file 100 MB tetap
        // ditegakkan AgentUpdateUploadService.
        var sizeFeature = request.HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
        if (sizeFeature is { IsReadOnly: false })
        {
            sizeFeature.MaxRequestBodySize = AgentUpdateUploadService.MaxUploadBytes + 1024 * 1024;
        }

        IFormCollection form;
        try
        {
            form = await request.ReadFormAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (BadHttpRequestException)
        {
            return InvalidPackage($"Ukuran file melebihi batas {AgentUpdateUploadService.MaxUploadBytes / 1024 / 1024} MB.");
        }
        catch (InvalidDataException)
        {
            return InvalidPackage("Body harus multipart/form-data dengan file zip.");
        }

        var file = form.Files.Count > 0 ? form.Files["file"] ?? form.Files[0] : null;
        if (file is null || file.Length == 0)
        {
            return InvalidPackage("Field 'file' wajib berisi file zip paket Agent.");
        }

        var version = GetFormString(form, "version");
        var sha256 = GetFormString(form, "sha256");
        var minServiceVersion = GetFormString(form, "min_service_version");
        var actor = AuditLog.Actor(_auth, request);
        await using var stream = file.OpenReadStream();
        var result = await _uploadService.StageAsync(
            version ?? string.Empty,
            sha256 ?? string.Empty,
            minServiceVersion,
            stream,
            file.Length,
            actor,
            cancellationToken).ConfigureAwait(false);
        if (!result.Ok)
        {
            return Results.Json(new { error = result.Error, code = result.Code }, statusCode: 400);
        }

        var staged = result.Staged!;
        _sqlite.AddAuditEntry(actor, $"mengunggah paket update Agent {staged.Version} (menunggu verifikasi)");
        return Results.Ok(new
        {
            ok = true,
            version = staged.Version,
            sha256_expected = staged.ExpectedSha256,
            sha256_computed = staged.ComputedSha256,
            sha256_match = string.Equals(staged.ComputedSha256, staged.ExpectedSha256, StringComparison.OrdinalIgnoreCase),
            size_bytes = staged.SizeBytes,
            verified = false,
        });
    }

    /// <summary>
    /// Verifikasi paket staged {version}: hash dihitung ulang dari disk.
    /// Tidak cocok -&gt; 400 dengan pesan persis
    /// (WP-UPD-008); tombol Update Now tetap mati.
    /// </summary>
    public async Task<IResult> VerifyAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        var (version, error) = await ReadVersionAsync(request, cancellationToken).ConfigureAwait(false);
        if (error is not null)
        {
            return error;
        }

        var result = _uploadService.Verify(version!);
        if (!result.Ok)
        {
            return Results.Json(new { error = result.Error, code = result.Code }, statusCode: 400);
        }

        var actor = AuditLog.Actor(_auth, request);
        _sqlite.AddAuditEntry(actor, $"memverifikasi paket update Agent {result.Version}");
        return Results.Ok(new
        {
            ok = true,
            version = result.Version,
            sha256 = result.Staged!.ComputedSha256,
            verified = true,
        });
    }

    /// <summary>
    /// Terbitkan paket staged yang sudah terverifikasi (Update Now):
    /// pasang paket + tulis ulang manifest secara atomik. Paket yang
    /// belum terverifikasi -&gt; 400 (WP-UPD-011).
    /// </summary>
    // Publish/rollback mengganti kode yang dijalankan semua PC: hanya
    // Admin utama. Upload/verify/reload tetap semua admin.
    private bool CallerIsMainAdmin(HttpRequest request)
    {
        var token = request.Cookies[AdminAuthService.CookieName];
        return _auth.TryGetSessionUsername(token, out var username)
            && !string.IsNullOrEmpty(username)
            && _accounts.GetMainAdmin() is { } main
            && string.Equals(main.Username, username, StringComparison.OrdinalIgnoreCase);
    }

    private static IResult NotMainAdmin() => Results.Json(
        new { error = "Hanya Admin utama yang bisa menerbitkan update Agent.", code = "WP-AUTH-011" },
        statusCode: 403);

    public async Task<IResult> PublishAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (!CallerIsMainAdmin(request))
        {
            return NotMainAdmin();
        }
        var (version, error) = await ReadVersionAsync(request, cancellationToken).ConfigureAwait(false);
        if (error is not null)
        {
            return error;
        }

        var result = _uploadService.Publish(version!);
        if (!result.Ok)
        {
            var status = result.Code == "WP-UPD-007" ? 500 : 400;
            return Results.Json(new { error = result.Error, code = result.Code }, statusCode: status);
        }

        var actor = AuditLog.Actor(_auth, request);
        _sqlite.AddAuditEntry(actor, $"menerbitkan update Agent {result.Version}");
        _logger.LogInformation("Update Agent {Version} diterbitkan oleh '{Actor}'", result.Version, actor);
        return Results.Ok(new
        {
            ok = true,
            version = result.Version,
            min_service_version = result.Staged!.MinServiceVersion ?? result.Version,
        });
    }

    /// <summary>
    /// Kembalikan manifest ke versi yang paket + manifest-nya masih
    /// tersimpan (paket lama tidak pernah dihapus saat publish).
    /// </summary>
    public async Task<IResult> RollbackAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (!CallerIsMainAdmin(request))
        {
            return NotMainAdmin();
        }
        var (version, error) = await ReadVersionAsync(request, cancellationToken).ConfigureAwait(false);
        if (error is not null)
        {
            return error;
        }

        var result = _uploadService.Rollback(version!);
        if (!result.Ok)
        {
            var status = result.Code == "WP-UPD-007" ? 500 : 400;
            return Results.Json(new { error = result.Error, code = result.Code }, statusCode: status);
        }

        var actor = AuditLog.Actor(_auth, request);
        _sqlite.AddAuditEntry(actor, $"mengembalikan update Agent ke {result.Version}");
        _logger.LogInformation("Update Agent dikembalikan ke {Version} oleh '{Actor}'", result.Version, actor);
        return Results.Ok(new { ok = true, version = result.Version });
    }

    /// <summary>Status staged satu versi (untuk dashboard sesudah refresh
    /// halaman: apakah sudah diunggah, hash cocok atau tidak, sudah
    /// terverifikasi atau belum).</summary>
    public IResult GetStaged(string version)
    {
        var staged = _uploadService.GetStaged(version);
        if (staged is null)
        {
            return Results.NotFound(new { error = $"Belum ada paket update Agent versi '{version}' yang diunggah." });
        }

        return Results.Ok(new
        {
            version = staged.Version,
            expected_sha256 = staged.ExpectedSha256,
            computed_sha256 = staged.ComputedSha256,
            sha256_match = string.Equals(staged.ComputedSha256, staged.ExpectedSha256, StringComparison.OrdinalIgnoreCase),
            size_bytes = staged.SizeBytes,
            min_service_version = staged.MinServiceVersion,
            verified = staged.Verified,
            uploaded_by = staged.UploadedBy,
            uploaded_at = staged.UploadedAtUtc,
        });
    }

    /// <summary>Versi paket yang pernah diterbitkan (pilihan rollback).</summary>
    public IResult ListPublished()
    {
        return Results.Ok(new { versions = _uploadService.ListPublishedVersions() });
    }

    /// <summary>
    /// Check-for-updates server via GHCR (terpisah dari cek Agent;
    /// di Pengaturan). Dijalankan hanya saat admin mengklik —
    /// server tidak fetch internet di luar klik ini. Bila ghcr.io tidak
    /// bisa dihubungi, jawab ok=false (WP-UPD-009); bila versi server
    /// tidak diketahui, jawab ok=false (WP-UPD-010).
    /// </summary>
    public async Task<IResult> CheckServerAsync(CancellationToken cancellationToken)
    {
        var result = await _updateChecker.CheckAsync(cancellationToken).ConfigureAwait(false);
        if (!result.Ok)
        {
            return Results.Ok(new
            {
                ok = false,
                current_version = result.CurrentVersion,
                error = result.Error,
                code = result.Code,
                checked_at_utc = result.CheckedAtUtc,
            });
        }

        return Results.Ok(new
        {
            ok = true,
            current_version = result.CurrentVersion,
            latest_version = result.LatestVersion,
            update_available = result.UpdateAvailable,
            checked_at_utc = result.CheckedAtUtc,
        });
    }

    private static IResult InvalidPackage(string message)
        => Results.Json(new { error = message, code = "WP-UPD-011" }, statusCode: 400);

    private static string? GetFormString(IFormCollection form, string name)
        => form.TryGetValue(name, out var values) && !string.IsNullOrWhiteSpace(values.ToString())
            ? values.ToString().Trim()
            : null;

    private static async Task<(string? Version, IResult? Error)> ReadVersionAsync(
        HttpRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            using var reader = new StreamReader(request.Body);
            var body = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (null, InvalidPackage("Body JSON harus berupa object."));
            }

            var version = doc.RootElement.TryGetProperty("version", out var prop)
                && prop.ValueKind == JsonValueKind.String
                ? prop.GetString()
                : null;
            if (string.IsNullOrWhiteSpace(version))
            {
                return (null, InvalidPackage("Field 'version' wajib diisi."));
            }

            return (version.Trim(), null);
        }
        catch (JsonException)
        {
            return (null, InvalidPackage("Body JSON tidak valid."));
        }
    }

    /// <summary>Validasi Bearer client. Route /client/updates/... tidak
    /// membawa client_id, jadi token dicocokkan ke semua client terdaftar
    /// (TokenStore tidak punya lookup balik token → client; jumlah client
    /// kantor kecil, iterasi ini murah).</summary>
    private bool IsAuthorized(HttpRequest request)
    {
        var authHeader = request.Headers.Authorization.ToString();
        string? token = null;
        if (!string.IsNullOrEmpty(authHeader) && authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            token = authHeader["Bearer ".Length..].Trim();
        }

        if (string.IsNullOrEmpty(token))
        {
            return false;
        }

        foreach (var clientId in _tokenStore.ListClientIds())
        {
            if (_tokenStore.TryValidate(clientId, token, out var isValid) && isValid)
            {
                return true;
            }
        }

        return false;
    }
}
