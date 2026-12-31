using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace WorkPulse.Server.Services;

// Salinan verifier Core (konteks Docker server tidak memuat src/ Core).
// Jaga tetap sama dengan src/WorkPulse.Core/Update/SignedUpdatePackage.cs.

/// <summary>
/// Verifikasi paket update Agent bertanda tangan ECDSA P-256 (WP-UPD-012).
/// Klien percaya tanda tangan, bukan server: kunci publik terpin di kode,
/// kunci privat tidak pernah ada di server/CI/repo. Payload
/// META-INF/workpulse-update.json ditandatangani apa adanya (byte persis)
/// dengan domain separation; daftar file di dalamnya mengikat seluruh isi zip.
/// </summary>
public static class SignedUpdatePackage
{
    public const string PayloadEntry = "META-INF/workpulse-update.json";
    public const string SignatureEntry = "META-INF/workpulse-update.sig";
    public const string ErrorCode = "WP-UPD-012";
    public const string InvalidMessage = "Tanda tangan paket tidak valid, keamanan file diragukan";

    private static readonly byte[] Domain = Encoding.ASCII.GetBytes("WorkPulse.AgentUpdate.v1\n");

    /// <summary>Kunci publik terpin: aktif + cadangan. Rotasi hanya lewat MSI.</summary>
    public static IReadOnlyDictionary<string, string> PinnedPublicKeys { get; } =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["wp-update-2027-a"] = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEvueJIUFyHtjq+/oPgPt2rhf7fpirm6oIFmJ5frg4PGQW8+rvnI6YHwZoULY/PaqcV0p5fpnqyJDKpJxrbp+4Ig==",
            ["wp-update-2027-b"] = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEVkLWi8C6ndXTQXqhSU2ETL20y4AL9PbZz8UfMFSCgsZYUHp5H5k+KdDUUWw3j9rXiKNJ4vk8PzjobeZnfI4bBA==",
        };

    public sealed record Payload(
        string Version,
        string Kind,
        long Sequence,
        string? MinServiceVersion,
        DateTimeOffset IssuedAt,
        DateTimeOffset ExpiresAt,
        string KeyId);

    public sealed record Result(bool Ok, Payload? Payload, string? Error)
    {
        public static Result Fail(string error) => new(false, null, error);
    }

    /// <summary>Verifikasi zip di disk terhadap kunci terpin.</summary>
    public static Result Verify(string zipPath, DateTimeOffset? now = null)
        => Verify(zipPath, PinnedPublicKeys, now);

    /// <summary>Verifikasi dengan daftar kunci tertentu (tes memakai kunci uji).</summary>
    public static Result Verify(
        string zipPath,
        IReadOnlyDictionary<string, string> publicKeys,
        DateTimeOffset? now = null)
    {
        try
        {
            using var archive = ZipFile.OpenRead(zipPath);
            var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
            foreach (var entry in archive.Entries)
            {
                var name = entry.FullName.Replace('\\', '/');
                if (name.EndsWith('/'))
                {
                    continue;
                }

                if (name.StartsWith('/') || name.Split('/').Contains("..")
                    || ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                {
                    return Result.Fail("entri zip tidak aman");
                }

                if (!entries.TryAdd(name, entry))
                {
                    return Result.Fail("entri zip duplikat: " + name);
                }
            }

            if (!entries.TryGetValue(PayloadEntry, out var payloadEntry)
                || !entries.TryGetValue(SignatureEntry, out var signatureEntry))
            {
                return Result.Fail("paket tidak bertanda tangan");
            }

            var payloadBytes = ReadEntry(payloadEntry, 1024 * 1024);
            var signature = ReadEntry(signatureEntry, 4096);
            if (payloadBytes is null || signature is null || signature.Length != 64)
            {
                return Result.Fail("payload/tanda tangan tidak valid");
            }

            using var doc = JsonDocument.Parse(payloadBytes);
            var root = doc.RootElement;
            if (root.GetProperty("schema").GetInt32() != 1
                || root.GetProperty("product").GetString() != "WorkPulse.Agent")
            {
                return Result.Fail("skema/produk payload tidak dikenal");
            }

            var kind = root.GetProperty("kind").GetString();
            var version = root.GetProperty("version").GetString();
            var keyId = root.GetProperty("key_id").GetString();
            var sequence = root.GetProperty("sequence").GetInt64();
            var issuedAt = root.GetProperty("issued_at").GetDateTimeOffset();
            var expiresAt = root.GetProperty("expires_at").GetDateTimeOffset();
            var minService = root.TryGetProperty("min_service_version", out var min)
                && min.ValueKind == JsonValueKind.String ? min.GetString() : null;

            if (kind is not ("update" or "rollback")
                || string.IsNullOrWhiteSpace(version) || !Version.TryParse(version, out _)
                || sequence <= 0 || string.IsNullOrWhiteSpace(keyId)
                || expiresAt <= issuedAt)
            {
                return Result.Fail("payload tidak valid");
            }

            var at = now ?? DateTimeOffset.UtcNow;
            if (at > expiresAt)
            {
                return Result.Fail("paket kedaluwarsa");
            }

            if (!publicKeys.TryGetValue(keyId, out var spkiBase64))
            {
                return Result.Fail("key_id tidak terpin: " + keyId);
            }

            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(spkiBase64), out _);
            var signed = new byte[Domain.Length + payloadBytes.Length];
            Domain.CopyTo(signed, 0);
            payloadBytes.CopyTo(signed, Domain.Length);
            if (!ecdsa.VerifyData(signed, signature, HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            {
                return Result.Fail("tanda tangan tidak cocok");
            }

            // Daftar file wajib tepat sama dengan isi zip di luar META-INF.
            var listed = new Dictionary<string, (long Size, string Sha256)>(StringComparer.Ordinal);
            foreach (var file in root.GetProperty("files").EnumerateArray())
            {
                var path = file.GetProperty("path").GetString()!;
                if (!listed.TryAdd(path,
                        (file.GetProperty("size").GetInt64(),
                         file.GetProperty("sha256").GetString()!)))
                {
                    return Result.Fail("daftar file duplikat: " + path);
                }
            }

            var actual = entries.Keys
                .Where(k => k is not (PayloadEntry or SignatureEntry))
                .ToHashSet(StringComparer.Ordinal);
            if (!actual.SetEquals(listed.Keys) || actual.Count == 0)
            {
                return Result.Fail("daftar file tidak sama dengan isi zip");
            }

            foreach (var (path, expected) in listed)
            {
                var entry = entries[path];
                if (entry.Length != expected.Size)
                {
                    return Result.Fail("ukuran file tidak cocok: " + path);
                }

                using var stream = entry.Open();
                var hash = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
                if (!string.Equals(hash, expected.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    return Result.Fail("hash file tidak cocok: " + path);
                }
            }

            return new Result(true,
                new Payload(version, kind, sequence, minService, issuedAt, expiresAt, keyId), null);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException
                                       or KeyNotFoundException or FormatException
                                       or CryptographicException or IOException
                                       or InvalidOperationException)
        {
            return Result.Fail(ex.Message);
        }
    }

    private static byte[]? ReadEntry(ZipArchiveEntry entry, long maxBytes)
    {
        if (entry.Length > maxBytes)
        {
            return null;
        }

        using var stream = entry.Open();
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }
}
