using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace WorkPulse.Server.Services;

/// <summary>
/// Upload paket update Agent lewat dashboard (rilis v1.0.0, Agent saja;
/// server TIDAK pernah self-update lewat dashboard — server di-update
/// lewat `docker compose pull` dari GHCR).
///
/// Alur: Unggah -> Verifikasi -> Update Now.
/// - Unggah: file zip + versi + SHA-256 yang diharapkan (dari checksum
///   Release) disimpan sebagai staged (belum aktif); hash file yang
///   diterima dihitung saat streaming dan dibandingkan — hasilnya
///   dikembalikan, tapi unggah TIDAK gagal bila tidak cocok.
/// - Verifikasi: hash dihitung ulang dari file staged dan dibandingkan
///   dengan yang diharapkan; bila tidak cocok dijawab 400 dengan pesan
///   persis "SHA 256 Gagal, keamanan file diragukan" (WP-UPD-008) dan
///   tombol Update Now tetap mati. Bila cocok, staged ditandai
///   terverifikasi.
/// - Update Now (publish): hanya bila staged sudah terverifikasi.
///   Paket dipasang ke &lt;updates&gt;/&lt;versi&gt;/WorkPulseAgent.zip dan
///   manifest.json ditulis ulang secara atomik; paket versi lama tetap
///   tersimpan di direktorinya (rollback = tulis ulang manifest ke versi
///   lama itu). Manifest tiap versi juga disimpan di direktorinya
///   (&lt;versi&gt;/manifest.json) supaya rollback selalu punya manifest
///   yang konsisten dengan paketnya.
///
/// Pengaman: batas ukuran 100 MB; entri zip divalidasi (tolak path
/// absolut / traversal `..` — zip slip); versi harus SemVer X.Y.Z;
/// manifest hasil publish divalidasi lewat UpdateManifestStore.Parse
/// (aturan WP-UPD-005 ikut berlaku: min_service_version tidak boleh di
/// atas versi Agent yang ditawarkan).
/// </summary>
public sealed class AgentUpdateUploadService
{
    /// <summary>Batas ukuran file yang diunggah (paket Agent ~37 MB).</summary>
    public const long MaxUploadBytes = 100L * 1024 * 1024;

    /// <summary>Pesan persis saat verifikasi SHA-256 gagal.</summary>
    public const string ShaMismatchMessage = "SHA 256 Gagal, keamanan file diragukan";

    private static readonly Regex SemverRegex = new(
        @"^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$",
        RegexOptions.Compiled);

    private readonly string _updatesDirectory;
    private readonly string _stagingDirectory;
    private readonly UpdateManifestStore _manifestStore;
    private readonly ILogger<AgentUpdateUploadService> _logger;
    private readonly object _lock = new();

    /// <summary>Seam tes saja (InternalsVisibleTo): kunci uji menggantikan
    /// kunci terpin. Produksi selalu null = kunci terpin di Core.</summary>
    internal static IReadOnlyDictionary<string, string>? TestPublicKeysOverride;

    public AgentUpdateUploadService(
        string updatesDirectory,
        UpdateManifestStore manifestStore,
        ILogger<AgentUpdateUploadService>? logger = null)
    {
        _updatesDirectory = updatesDirectory ?? throw new ArgumentNullException(nameof(updatesDirectory));
        _stagingDirectory = Path.Combine(updatesDirectory, ".staging");
        _manifestStore = manifestStore ?? throw new ArgumentNullException(nameof(manifestStore));
        _logger = logger ?? NullLogger<AgentUpdateUploadService>.Instance;
    }

    /// <summary>Paket staged (sudah diunggah, belum tentu terverifikasi).</summary>
    public sealed record StagedPackage(
        string Version,
        string ExpectedSha256,
        string ComputedSha256,
        long SizeBytes,
        string? MinServiceVersion,
        bool Verified,
        string UploadedBy,
        string UploadedAtUtc,
        long Sequence = 0,
        string Kind = "update",
        string? KeyId = null);

    /// <summary>Hasil unggah / verifikasi / publish / rollback.</summary>
    public sealed record OperationResult(
        bool Ok,
        StagedPackage? Staged,
        string? Version,
        string? Error,
        string? Code);

    /// <summary>True bila versi berupa SemVer stabil X.Y.Z (tanpa leading
    /// zero, tanpa akhiran prerelease).</summary>
    internal static bool IsValidSemver(string? version)
        => !string.IsNullOrWhiteSpace(version) && SemverRegex.IsMatch(version.Trim());

    /// <summary>True bila nilai berupa hex SHA-256 64 karakter.</summary>
    internal static bool IsValidSha256(string? value)
        => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    /// <summary>
    /// Simpan file yang diunggah sebagai staged. Hash dihitung saat
    /// streaming; bila tidak cocok dengan yang diharapkan, unggah tetap
    /// berhasil (Ok=true, Sha256Match=false di Staged) — penolakan terjadi
    /// di Verify, sesuai alur Unggah -&gt; Verifikasi -&gt; Update Now.
    /// </summary>
    public async Task<OperationResult> StageAsync(
        string version,
        string expectedSha256,
        string? minServiceVersion,
        Stream content,
        long? contentLength,
        string uploadedBy,
        CancellationToken cancellationToken)
    {
        if (!IsValidSemver(version))
        {
            return Fail(null, "Field 'version' wajib berupa SemVer X.Y.Z (mis. 1.0.0).", "WP-UPD-011");
        }

        version = version.Trim();
        if (!IsValidSha256(expectedSha256))
        {
            return Fail(null, "Field 'sha256' wajib berupa hex SHA-256 64 karakter.", "WP-UPD-011");
        }

        expectedSha256 = expectedSha256.ToLowerInvariant();
        if (minServiceVersion is not null)
        {
            minServiceVersion = minServiceVersion.Trim();
            if (!Version.TryParse(minServiceVersion, out var min)
                || !Version.TryParse(version, out var offered)
                || min > offered)
            {
                return Fail(null, "Field 'min_service_version' harus nomor versi dan tidak boleh di atas versi Agent yang ditawarkan.", "WP-UPD-011");
            }
        }

        if (contentLength is > MaxUploadBytes)
        {
            return Fail(null, $"Ukuran file melebihi batas {MaxUploadBytes / 1024 / 1024} MB.", "WP-UPD-011");
        }

        Directory.CreateDirectory(_stagingDirectory);
        var stagedPath = StagedPackagePath(version);
        var tempPath = stagedPath + ".tmp-" + Guid.NewGuid().ToString("N");
        string computedSha256;
        long sizeBytes;
        try
        {
            await using (var fileStream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[81920];
                sizeBytes = 0;
                int read;
                while ((read = await content.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    sizeBytes += read;
                    if (sizeBytes > MaxUploadBytes)
                    {
                        fileStream.Close();
                        File.Delete(tempPath);
                        return Fail(null, $"Ukuran file melebihi batas {MaxUploadBytes / 1024 / 1024} MB.", "WP-UPD-011");
                    }

                    hash.AppendData(buffer, 0, read);
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                }

                computedSha256 = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            }

            var zipError = ValidateZip(tempPath);
            if (zipError is not null)
            {
                File.Delete(tempPath);
                return Fail(null, zipError, "WP-UPD-011");
            }

            File.Move(tempPath, stagedPath, overwrite: true);
        }
        catch (OperationCanceledException)
        {
            TryDelete(tempPath);
            throw;
        }

        var staged = new StagedPackage(
            version,
            expectedSha256,
            computedSha256,
            sizeBytes,
            minServiceVersion,
            Verified: false,
            UploadedBy: uploadedBy,
            UploadedAtUtc: DateTimeOffset.UtcNow.ToString("O"));
        WriteStagedState(staged);
        _logger.LogInformation(
            "Paket update Agent {Version} diunggah oleh '{Actor}' ({Size} byte, SHA cocok: {Match})",
            version, uploadedBy, sizeBytes,
            string.Equals(computedSha256, expectedSha256, StringComparison.OrdinalIgnoreCase));
        return new OperationResult(true, staged, version, null, null);
    }

    /// <summary>
    /// Verifikasi paket staged: hash dihitung ulang dan dibandingkan
    /// dengan yang diharapkan; isi zip + manifest hasil publish ikut
    /// divalidasi. Gagal SHA-256 -&gt; pesan persis (WP-UPD-008); staged TIDAK
    /// ditandai terverifikasi.
    /// </summary>
    public OperationResult Verify(string version)
    {
        if (!IsValidSemver(version))
        {
            return Fail(null, "Field 'version' wajib berupa SemVer X.Y.Z (mis. 1.0.0).", "WP-UPD-011");
        }

        version = version.Trim();
        var staged = ReadStagedState(version);
        if (staged is null || !File.Exists(StagedPackagePath(version)))
        {
            return Fail(null, $"Belum ada paket update Agent versi '{version}' yang diunggah.", "WP-UPD-011");
        }

        var computedSha256 = ComputeFileSha256(StagedPackagePath(version));
        if (!string.Equals(computedSha256, staged.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning(
                "Verifikasi SHA-256 paket update Agent {Version} gagal (WP-UPD-008)",
                version);
            return Fail(staged, ShaMismatchMessage, "WP-UPD-008");
        }

        var zipError = ValidateZip(StagedPackagePath(version));
        if (zipError is not null)
        {
            return Fail(staged, zipError, "WP-UPD-011");
        }

        var signed = VerifySigned(StagedPackagePath(version), staged);
        if (signed.Error is not null)
        {
            return Fail(staged, SignedUpdatePackage.InvalidMessage, SignedUpdatePackage.ErrorCode);
        }
        staged = signed.Staged!;

        var manifestJson = BuildManifestJson(staged with { ComputedSha256 = computedSha256 });
        try
        {
            UpdateManifestStore.Parse(manifestJson);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException)
        {
            return Fail(staged, $"Manifest hasil publish tidak valid: {ex.Message}", "WP-UPD-011");
        }

        var verified = staged with { ComputedSha256 = computedSha256, Verified = true };
        WriteStagedState(verified);
        _logger.LogInformation("Paket update Agent {Version} terverifikasi (SHA-256 cocok)", version);
        return new OperationResult(true, verified, version, null, null);
    }

    /// <summary>
    /// Terbitkan paket staged yang sudah terverifikasi: paket dipasang ke
    /// &lt;updates&gt;/&lt;versi&gt;/ dan manifest.json ditulis ulang secara
    /// atomik. Paket versi lama tetap tersimpan (rollback). Staging
    /// dihapus sesudah publish berhasil.
    /// </summary>
    public OperationResult Publish(string version)
    {
        if (!IsValidSemver(version))
        {
            return Fail(null, "Field 'version' wajib berupa SemVer X.Y.Z (mis. 1.0.0).", "WP-UPD-011");
        }

        version = version.Trim();
        lock (_lock)
        {
            var staged = ReadStagedState(version);
            if (staged is null || !File.Exists(StagedPackagePath(version)))
            {
                return Fail(null, $"Belum ada paket update Agent versi '{version}' yang diunggah.", "WP-UPD-011");
            }

            if (!staged.Verified)
            {
                return Fail(staged, $"Paket update Agent versi '{version}' belum terverifikasi — verifikasi dulu sebelum Update Now.", "WP-UPD-011");
            }

            var computedSha256 = ComputeFileSha256(StagedPackagePath(version));
            if (!string.Equals(computedSha256, staged.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                return Fail(staged, ShaMismatchMessage, "WP-UPD-008");
            }

            var signed = VerifySigned(StagedPackagePath(version), staged);
            if (signed.Error is not null)
            {
                return Fail(staged, SignedUpdatePackage.InvalidMessage, SignedUpdatePackage.ErrorCode);
            }
            var verified = signed.Staged! with { ComputedSha256 = computedSha256 };
            var versionDir = Path.Combine(_updatesDirectory, version);
            Directory.CreateDirectory(versionDir);
            var targetPackage = Path.Combine(versionDir, "WorkPulseAgent.zip");
            File.Move(StagedPackagePath(version), targetPackage, overwrite: true);

            var manifestJson = BuildManifestJson(verified);
            try
            {
                UpdateManifestStore.Parse(manifestJson);
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException)
            {
                return Fail(verified, $"Manifest hasil publish tidak valid: {ex.Message}", "WP-UPD-011");
            }

            // Manifest tiap versi disimpan di direktorinya (rollback).
            File.WriteAllText(Path.Combine(versionDir, "manifest.json"), manifestJson);
            WriteManifestAtomic(manifestJson);
            try
            {
                _manifestStore.Reload();
            }
            catch (InvalidDataException ex)
            {
                return Fail(verified, $"manifest.json tidak bisa dibaca sesudah publish: {ex.Message}", "WP-UPD-007");
            }

            TryDelete(StagedStatePath(version));
            _logger.LogInformation("Update Agent {Version} diterbitkan (manifest + paket)", version);
            return new OperationResult(true, verified, version, null, null);
        }
    }

    /// <summary>
    /// Kembalikan manifest ke versi yang paket + manifest-nya masih
    /// tersimpan (paket lama tidak pernah dihapus saat publish).
    /// </summary>
    public OperationResult Rollback(string version)
    {
        if (!IsValidSemver(version))
        {
            return Fail(null, "Field 'version' wajib berupa SemVer X.Y.Z (mis. 1.0.0).", "WP-UPD-011");
        }

        version = version.Trim();
        lock (_lock)
        {
            var versionDir = Path.Combine(_updatesDirectory, version);
            var packagePath = Path.Combine(versionDir, "WorkPulseAgent.zip");
            var manifestPath = Path.Combine(versionDir, "manifest.json");
            if (!File.Exists(packagePath) || !File.Exists(manifestPath))
            {
                return Fail(null, $"Tidak ada paket update Agent versi '{version}' yang bisa dikembalikan.", "WP-UPD-011");
            }

            var manifestJson = File.ReadAllText(manifestPath);
            try
            {
                UpdateManifestStore.Parse(manifestJson);
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException)
            {
                return Fail(null, $"Manifest tersimpan versi '{version}' tidak valid: {ex.Message}", "WP-UPD-007");
            }

            var parsed = UpdateManifestStore.Parse(manifestJson);
            var signed = SignedUpdatePackage.Verify(packagePath, TestPublicKeysOverride ?? SignedUpdatePackage.PinnedPublicKeys);
            if (!signed.Ok || signed.Payload!.Version != version
                || signed.Payload.Sequence <= (_manifestStore.Manifest?.Sequence ?? 0))
            {
                return Fail(null, SignedUpdatePackage.InvalidMessage, SignedUpdatePackage.ErrorCode);
            }
            _ = parsed;
            WriteManifestAtomic(manifestJson);
            try
            {
                _manifestStore.Reload();
            }
            catch (InvalidDataException ex)
            {
                return Fail(null, $"manifest.json tidak bisa dibaca sesudah rollback: {ex.Message}", "WP-UPD-007");
            }

            _logger.LogInformation("Update Agent dikembalikan ke versi {Version}", version);
            return new OperationResult(true, null, version, null, null);
        }
    }

    /// <summary>Staging state satu versi; null bila belum pernah diunggah.</summary>
    public StagedPackage? GetStaged(string version)
    {
        if (!IsValidSemver(version))
        {
            return null;
        }

        return ReadStagedState(version.Trim());
    }

    /// <summary>Versi paket yang pernah diterbitkan (paket masih di disk),
    /// diurutkan menaik — untuk pilihan rollback di dashboard.</summary>
    public IReadOnlyList<string> ListPublishedVersions()
    {
        if (!Directory.Exists(_updatesDirectory))
        {
            return Array.Empty<string>();
        }

        var versions = new List<string>();
        foreach (var dir in Directory.EnumerateDirectories(_updatesDirectory))
        {
            var name = Path.GetFileName(dir);
            if (name.StartsWith('.'))
            {
                continue;
            }

            if (IsValidSemver(name) && File.Exists(Path.Combine(dir, "WorkPulseAgent.zip")))
            {
                versions.Add(name);
            }
        }

        versions.Sort((a, b) => new Version(a).CompareTo(new Version(b)));
        return versions;
    }

    private (StagedPackage? Staged, string? Error) VerifySigned(string path, StagedPackage staged)
    {
        var result = SignedUpdatePackage.Verify(path, TestPublicKeysOverride ?? SignedUpdatePackage.PinnedPublicKeys);
        if (!result.Ok || result.Payload is null)
        {
            _logger.LogWarning("Paket update Agent {Version} ditolak: {Error} (WP-UPD-012)", staged.Version, result.Error);
            return (null, result.Error ?? "invalid");
        }
        var payload = result.Payload;
        if (payload.Version != staged.Version
            || (staged.MinServiceVersion is not null && payload.MinServiceVersion != staged.MinServiceVersion)
            || payload.Sequence <= (_manifestStore.Manifest?.Sequence ?? 0))
        {
            _logger.LogWarning("Paket update Agent {Version} ditolak: payload/sequence tidak cocok (WP-UPD-012)", staged.Version);
            return (null, "payload mismatch");
        }
        return (staged with
        {
            Sequence = payload.Sequence,
            Kind = payload.Kind,
            KeyId = payload.KeyId,
            MinServiceVersion = payload.MinServiceVersion ?? staged.MinServiceVersion,
        }, null);
    }

    private string StagedPackagePath(string version) => Path.Combine(_stagingDirectory, version + ".zip");

    private string StagedStatePath(string version) => Path.Combine(_stagingDirectory, version + ".json");

    private static OperationResult Fail(StagedPackage? staged, string error, string code)
        => new(false, staged, staged?.Version, error, code);

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Hitung SHA-256 file (dipakai Verify/Publish — hitung ulang
    /// dari disk, bukan percaya nilai saat upload).</summary>
    private static string ComputeFileSha256(string path)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var stream = File.OpenRead(path);
        var buffer = new byte[81920];
        int read;
        while ((read = stream.Read(buffer)) > 0)
        {
            hash.AppendData(buffer, 0, read);
        }

        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    /// <summary>
    /// Validasi isi zip: harus bisa dibuka, minimal satu entri file, dan
    /// tidak ada entri dengan path absolut / traversal `..` (zip slip).
    /// Kembalikan pesan galat, atau null bila valid.
    /// </summary>
    private static string? ValidateZip(string path)
    {
        try
        {
            using var archive = ZipFile.OpenRead(path);
            // Batas anti zip-bomb: paket Agent self-contained puluhan MB,
            // batas ini jauh di atas kebutuhan sah.
            const int maxEntries = 2000;
            const long maxUncompressedBytes = 500L * 1024 * 1024;
            if (archive.Entries.Count > maxEntries)
            {
                return "Isi zip tidak valid: terlalu banyak entri.";
            }

            var fileEntries = 0;
            long totalUncompressed = 0;
            foreach (var entry in archive.Entries)
            {
                // Entri symlink Unix (file-type 0xA000) ditolak: ekstraksi
                // di client tidak boleh mengikuti tautan keluar folder.
                var unixMode = (entry.ExternalAttributes >> 16) & 0xF000;
                if (unixMode == 0xA000)
                {
                    return "Isi zip tidak valid: entri symlink.";
                }

                totalUncompressed += entry.Length;
                if (totalUncompressed > maxUncompressedBytes)
                {
                    return "Isi zip tidak valid: ukuran hasil ekstrak terlalu besar.";
                }

                var name = entry.FullName.Replace('\\', '/');
                if (name.StartsWith('/'))
                {
                    return "Isi zip tidak valid: entri dengan path absolut.";
                }

                if (Regex.IsMatch(name, @"^[a-zA-Z]:"))
                {
                    return "Isi zip tidak valid: entri dengan path drive.";
                }

                var segments = name.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (segments.Contains(".."))
                {
                    return "Isi zip tidak valid: entri dengan traversal path (..).";
                }

                if (!name.EndsWith('/'))
                {
                    fileEntries++;
                }
            }

            if (fileEntries == 0)
            {
                return "Isi zip tidak valid: tidak ada file di dalam zip.";
            }

            return null;
        }
        catch (InvalidDataException)
        {
            return "File bukan zip yang valid.";
        }
    }

    /// <summary>Bangun JSON manifest untuk versi ini (min_service_version
    /// = yang diisi admin, atau versi Agent bila tidak diisi).</summary>
    private static string BuildManifestJson(StagedPackage staged)
    {
        var manifest = new Dictionary<string, object?>
        {
            ["version"] = staged.Version,
            ["published_at"] = DateTimeOffset.UtcNow.ToString("O"),
            ["agent"] = new Dictionary<string, object?>
            {
                ["version"] = staged.Version,
                ["url"] = "/client/updates/package/" + staged.Version,
                ["sha256"] = staged.ComputedSha256,
                ["size_bytes"] = staged.SizeBytes,
            },
            ["min_service_version"] = staged.MinServiceVersion ?? staged.Version,
            ["sequence"] = staged.Sequence,
            ["kind"] = staged.Kind,
            ["key_id"] = staged.KeyId,
        };
        return JsonSerializer.Serialize(manifest);
    }

    /// <summary>Tulis manifest.json aktif secara atomik (file sementara +
    /// pindah timpa di direktori yang sama).</summary>
    private void WriteManifestAtomic(string manifestJson)
    {
        var manifestPath = Path.Combine(_updatesDirectory, "manifest.json");
        var tempPath = manifestPath + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(tempPath, manifestJson);
        File.Move(tempPath, manifestPath, overwrite: true);
    }

    private void WriteStagedState(StagedPackage staged)
    {
        Directory.CreateDirectory(_stagingDirectory);
        var state = new Dictionary<string, object?>
        {
            ["version"] = staged.Version,
            ["expected_sha256"] = staged.ExpectedSha256,
            ["computed_sha256"] = staged.ComputedSha256,
            ["size_bytes"] = staged.SizeBytes,
            ["min_service_version"] = staged.MinServiceVersion,
            ["verified"] = staged.Verified,
            ["uploaded_by"] = staged.UploadedBy,
            ["uploaded_at"] = staged.UploadedAtUtc,
            ["sequence"] = staged.Sequence,
            ["kind"] = staged.Kind,
            ["key_id"] = staged.KeyId,
        };
        var tempPath = StagedStatePath(staged.Version) + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(tempPath, JsonSerializer.Serialize(state));
        File.Move(tempPath, StagedStatePath(staged.Version), overwrite: true);
    }

    private StagedPackage? ReadStagedState(string version)
    {
        var path = StagedStatePath(version);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            return new StagedPackage(
                root.GetProperty("version").GetString()!,
                root.GetProperty("expected_sha256").GetString()!,
                root.GetProperty("computed_sha256").GetString()!,
                root.GetProperty("size_bytes").GetInt64(),
                root.TryGetProperty("min_service_version", out var min) && min.ValueKind == JsonValueKind.String
                    ? min.GetString()
                    : null,
                root.TryGetProperty("verified", out var verified) && verified.GetBoolean(),
                root.TryGetProperty("uploaded_by", out var by) && by.ValueKind == JsonValueKind.String
                    ? by.GetString() ?? string.Empty
                    : string.Empty,
                root.TryGetProperty("uploaded_at", out var at) && at.ValueKind == JsonValueKind.String
                    ? at.GetString() ?? string.Empty
                    : string.Empty,
                root.TryGetProperty("sequence", out var seq) ? seq.GetInt64() : 0,
                root.TryGetProperty("kind", out var kind) ? kind.GetString() ?? "update" : "update",
                root.TryGetProperty("key_id", out var key) && key.ValueKind == JsonValueKind.String ? key.GetString() : null);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or KeyNotFoundException)
        {
            _logger.LogWarning(ex, "State staged versi {Version} tidak bisa dibaca", version);
            return null;
        }
    }
}
