using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WorkPulse.Core.Update;

// Alat offline penandatangan paket update Agent. Kunci privat tidak pernah
// masuk repo/server/CI; jalankan hanya di mesin pemegang kunci.
// sign --dir <publish> --version X.Y.Z --sequence N --key <pem> --key-id <id>
//      [--kind update|rollback] [--min-service X.Y.Z] [--days 180] --out <zip>
// verify --zip <zip>
var argsList = args.ToList();
string? Opt(string name)
{
    var i = argsList.IndexOf(name);
    return i >= 0 && i + 1 < argsList.Count ? argsList[i + 1] : null;
}

if (argsList.Count == 0)
{
    Console.Error.WriteLine("pakai: sign --dir .. --version .. --sequence .. --key .. --key-id .. --out .. | verify --zip ..");
    return 2;
}

if (argsList[0] == "verify")
{
    var zip = Opt("--zip") ?? throw new ArgumentException("--zip wajib");
    var result = SignedUpdatePackage.Verify(zip);
    Console.WriteLine(result.Ok
        ? $"OK {result.Payload!.Kind} {result.Payload.Version} sequence {result.Payload.Sequence} key {result.Payload.KeyId}"
        : $"GAGAL: {result.Error}");
    return result.Ok ? 0 : 1;
}

if (argsList[0] != "sign")
{
    Console.Error.WriteLine("perintah tidak dikenal: " + argsList[0]);
    return 2;
}

var dir = Opt("--dir") ?? throw new ArgumentException("--dir wajib");
var version = Opt("--version") ?? throw new ArgumentException("--version wajib");
var sequence = long.Parse(Opt("--sequence") ?? throw new ArgumentException("--sequence wajib"));
var keyPath = Opt("--key") ?? throw new ArgumentException("--key wajib");
var keyId = Opt("--key-id") ?? throw new ArgumentException("--key-id wajib");
var kind = Opt("--kind") ?? "update";
var minService = Opt("--min-service") ?? version;
var days = int.Parse(Opt("--days") ?? (kind == "rollback" ? "14" : "180"));
var outZip = Opt("--out") ?? throw new ArgumentException("--out wajib");

var files = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
    .Select(p => Path.GetRelativePath(dir, p).Replace('\\', '/'))
    .Where(p => !p.StartsWith("META-INF/", StringComparison.Ordinal))
    .OrderBy(p => p, StringComparer.Ordinal)
    .ToList();
if (files.Count == 0 || !files.Contains("WorkPulseAgent.exe"))
{
    Console.Error.WriteLine("folder publish harus berisi WorkPulseAgent.exe");
    return 1;
}

var now = DateTimeOffset.UtcNow;
var payload = new Dictionary<string, object?>
{
    ["schema"] = 1,
    ["product"] = "WorkPulse.Agent",
    ["kind"] = kind,
    ["version"] = version,
    ["sequence"] = sequence,
    ["min_service_version"] = minService,
    ["issued_at"] = now.ToString("yyyy-MM-ddTHH:mm:ssZ"),
    ["expires_at"] = now.AddDays(days).ToString("yyyy-MM-ddTHH:mm:ssZ"),
    ["key_id"] = keyId,
    ["files"] = files.Select(p =>
    {
        var full = Path.Combine(dir, p);
        return new Dictionary<string, object?>
        {
            ["path"] = p,
            ["size"] = new FileInfo(full).Length,
            ["sha256"] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(full))).ToLowerInvariant(),
        };
    }).ToList(),
};
var payloadBytes = JsonSerializer.SerializeToUtf8Bytes(payload);

using var ecdsa = ECDsa.Create();
ecdsa.ImportFromPem(File.ReadAllText(keyPath));
var domain = Encoding.ASCII.GetBytes("WorkPulse.AgentUpdate.v1\n");
var signed = domain.Concat(payloadBytes).ToArray();
var signature = ecdsa.SignData(signed, HashAlgorithmName.SHA256,
    DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

if (File.Exists(outZip))
{
    File.Delete(outZip);
}

using (var archive = ZipFile.Open(outZip, ZipArchiveMode.Create))
{
    foreach (var p in files)
    {
        archive.CreateEntryFromFile(Path.Combine(dir, p), p, CompressionLevel.Optimal);
    }

    WriteEntry(archive, SignedUpdatePackage.PayloadEntry, payloadBytes);
    WriteEntry(archive, SignedUpdatePackage.SignatureEntry, signature);
}

var zipHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(outZip))).ToLowerInvariant();
File.WriteAllText(outZip + ".sha256", $"{zipHash}  {Path.GetFileName(outZip)}\n");
Console.WriteLine($"OK {outZip} sha256 {zipHash}");
return 0;

static void WriteEntry(ZipArchive archive, string name, byte[] bytes)
{
    var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
    using var stream = entry.Open();
    stream.Write(bytes);
}
