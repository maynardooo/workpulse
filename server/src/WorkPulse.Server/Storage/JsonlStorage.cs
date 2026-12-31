using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using WorkPulse.Server.Models;

namespace WorkPulse.Server.Storage;

/// <summary>
/// Operasi berkas JSONL append-only per klien per hari.
/// Layout: <data_root>/<client_id>/activity_YYYY-MM-DD.jsonl
/// JSONL adalah sumber kebenaran; SQLite adalah read-model yang dapat di-rebuild dari sini.
/// </summary>
public sealed class JsonlStorage : IDisposable
{
    private readonly string _dataRoot;
    private readonly ILogger<JsonlStorage> _logger;

    /// <summary>
    /// SATU kunci untuk SEMUA tulis berkas JSONL (append ingest + tulis-ulang
    /// retensi). Tanpa ini, tulis-ulang prune (baca -> temp -> move) bisa
    /// menimpa append ingest yang datang di tengah, dan barisnya hilang.
    /// Kunci diambil per berkas, bukan per sweep: append ke berkas lain
    /// tidak pernah diblokir oleh sweep yang sedang berjalan.
    /// </summary>
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private bool _disposed;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) }
    };

    /// <summary>Konstruktor lama (tanpa logger): log prune dibuang.</summary>
    public JsonlStorage(string dataRoot)
        : this(dataRoot, null)
    {
    }

    public JsonlStorage(string dataRoot, ILogger<JsonlStorage>? logger)
    {
        _dataRoot = Path.GetFullPath(dataRoot);
        _logger = logger ?? NullLogger<JsonlStorage>.Instance;
    }

    /// <summary>
    /// Mengembalikan path lengkap berkas JSONL untuk klien dan tanggal tertentu.
    /// </summary>
    // client_id adalah satu segmen direktori di bawah data root. Nilai
    // yang mengandung separator, "..", atau path absolut ditolak supaya
    // ingest/hapus PC tidak bisa menulis/menghapus di luar data root.
    private string ResolveClientDir(string clientId)
    {
        if (string.IsNullOrWhiteSpace(clientId)
            || clientId.Contains('/') || clientId.Contains('\\')
            || clientId is "." or "..")
        {
            throw new ArgumentException("client_id tidak valid.", nameof(clientId));
        }
        var full = Path.GetFullPath(Path.Combine(_dataRoot, clientId));
        if (!full.StartsWith(_dataRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new ArgumentException("client_id tidak valid.", nameof(clientId));
        }
        return full;
    }

    public string GetPath(string clientId, string date)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", out _))
        {
            throw new ArgumentException("date harus yyyy-MM-dd.", nameof(date));
        }
        return Path.Combine(ResolveClientDir(clientId), $"activity_{date}.jsonl");
    }

    /// <summary>
    /// Menambahkan sejumlah baris ActivityLine ke berkas JSONL (append, flush ke disk).
    /// Diserialkan dengan kunci tulis supaya tidak bertabrakan dengan
    /// tulis-ulang retensi (PruneOlderThanAsync) pada berkas yang sama.
    /// </summary>
    public async Task AppendLinesAsync(string clientId, string date, IEnumerable<ActivityLine> lines, CancellationToken cancellationToken = default)
    {
        var path = GetPath(clientId, date);
        var dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);

        var sb = new StringBuilder();
        foreach (var line in lines)
        {
            sb.Append(JsonSerializer.Serialize(line, JsonOptions));
            sb.Append('\n');
        }

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await File.AppendAllTextAsync(path, sb.ToString(), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>
    /// Membaca semua baris ActivityLine dari berkas JSONL klien per hari.
    /// Baris yang tidak valid diabaikan.
    /// </summary>
    public List<ActivityLine> ReadLines(string clientId, string date)
    {
        var path = GetPath(clientId, date);
        if (!File.Exists(path))
            return new List<ActivityLine>();

        var result = new List<ActivityLine>();
        foreach (var line in File.ReadAllLines(path))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                var activityLine = JsonSerializer.Deserialize<ActivityLine>(line, JsonOptions);
                if (activityLine is not null)
                    result.Add(activityLine);
            }
            catch
            {
                // Baris rusak diabaikan saat pembacaan
            }
        }
        return result;
    }

    /// <summary>
    /// Mengembalikan semua path berkas JSONL untuk klien tertentu (semua tanggal).
    /// </summary>
    public IEnumerable<string> GetAllJsonlPaths(string clientId)
    {
        var clientDir = ResolveClientDir(clientId);
        if (!Directory.Exists(clientDir))
            return Enumerable.Empty<string>();

        return Directory.GetFiles(clientDir, "activity_*.jsonl");
    }

    /// <summary>
    /// Hapus semua berkas JSONL aktivitas untuk satu klien (semua tanggal),
    /// lalu hapus direktori klien bila sudah kosong. Tidak sentuh berkas
    /// klien lain. Mengembalikan jumlah berkas yang terhapus.
    /// Dipakai oleh endpoint hapus PC (tidak oleh retensi — retensi memakai
    /// PruneOlderThanAsync yang selektif per baris).
    /// </summary>
    public int DeleteClientJsonl(string clientId)
    {
        var clientDir = ResolveClientDir(clientId);
        if (!Directory.Exists(clientDir))
            return 0;

        var filesDeleted = 0;
        foreach (var path in Directory.GetFiles(clientDir, "activity_*.jsonl"))
        {
            try
            {
                File.Delete(path);
                filesDeleted++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Gagal menghapus JSONL klien, dilewati: {Path}", path);
            }
        }

        try
        {
            // Hapus direktori bila masih ada dan kosong (tidak ada berkas lain).
            if (Directory.Exists(clientDir) && Directory.GetFiles(clientDir).Length == 0)
                Directory.Delete(clientDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Gagal menghapus direktori klien, dilewati: {Dir}", clientDir);
        }

        return filesDeleted;
    }

    /// <summary>
    /// Retensi (M-O4, Fase 1.4): hapus baris JSONL yang `start`-nya lebih tua
    /// dari cutoff, dari SEMUA berkas activity_*.jsonl di semua client.
    /// Baris diputuskan satu per satu dari `start`-nya sendiri — TIDAK dari
    /// tanggal nama berkas: ingest memang menjamin keduanya sama, tapi
    /// prune tidak boleh bergantung pada invarian itu (berkas yang
    /// diletakkan manual / rusak tetap ditangani dengan benar).
    /// Baris yang tidak bisa diparse (JSON rusak / tanpa `start` valid)
    /// DIPERTAHANKAN — retensi hanya menghapus yang positif lebih tua
    /// dari cutoff, tidak pernah menghapus data yang tidak bisa
    /// diklasifikasi. Berkas yang semua barisnya terhapus ikut dihapus;
    /// berkas campuran ditulis ulang (temp + move, atomik); berkas tanpa
    /// baris tua tidak disentuh. Satu berkas yang gagal dibaca/ditulis
    /// dicatat + dilewati, bukan menggagalkan sweep.
    /// </summary>
    public async Task<JsonlPruneResult> PruneOlderThanAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default)
    {
        var filesDeleted = 0;
        var filesRewritten = 0;
        var linesDeleted = 0;
        var linesKeptUnparseable = 0;

        if (!Directory.Exists(_dataRoot))
        {
            return new JsonlPruneResult(0, 0, 0, 0);
        }

        foreach (var clientDir in Directory.GetDirectories(_dataRoot))
        {
            foreach (var path in Directory.GetFiles(clientDir, "activity_*.jsonl"))
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Kunci per berkas: baca + tulis-ulang/hapus harus atomik
                // terhadap append ingest ke berkas yang sama (lihat
                // _writeGate). Append ke berkas lain tidak terblokir.
                await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    var (deleted, rewritten, pruned, unparseable) = PruneOneFile(path, cutoff);
                    if (deleted)
                    {
                        filesDeleted++;
                    }
                    if (rewritten)
                    {
                        filesRewritten++;
                    }
                    linesDeleted += pruned;
                    linesKeptUnparseable += unparseable;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(ex, "Retensi: berkas JSONL dilewati (gagal dibaca/ditulis): {Path}", path);
                }
                finally
                {
                    _writeGate.Release();
                }
            }
        }

        return new JsonlPruneResult(filesDeleted, filesRewritten, linesDeleted, linesKeptUnparseable);
    }

    /// <summary>
    /// Prune satu berkas. Dipanggil di bawah _writeGate (lihat
    /// PruneOlderThanAsync). Mengembalikan (fileDihapus, fileDitulisUlang,
    /// barisDihapus, barisTakTerparseYangDipertahankan).
    /// </summary>
    private static (bool Deleted, bool Rewritten, int LinesDeleted, int LinesKeptUnparseable) PruneOneFile(string path, DateTimeOffset cutoff)
    {
        var rawLines = File.ReadAllLines(path);
        var kept = new List<string>(rawLines.Length);
        var linesDeleted = 0;
        var linesKeptUnparseable = 0;

        foreach (var raw in rawLines)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var start = TryParseStart(raw);
            if (start is null)
            {
                // Konservatif: baris gagal diparsing dipertahankan.
                kept.Add(raw);
                linesKeptUnparseable++;
                continue;
            }

            if (start.Value < cutoff)
            {
                linesDeleted++;
                continue;
            }

            kept.Add(raw);
        }

        if (linesDeleted == 0)
        {
            return (false, false, 0, linesKeptUnparseable);
        }

        if (kept.Count == 0)
        {
            File.Delete(path);
            return (true, false, linesDeleted, linesKeptUnparseable);
        }

        // Tulis-ulang atomik: temp di direktori yang sama, lalu move
        // menimpa. Nama temp tidak cocok pola activity_*.jsonl, jadi
        // rebuild tidak akan membacanya bila proses mati di tengah jalan.
        var tempPath = path + ".prune-tmp";
        try
        {
            File.WriteAllLines(tempPath, kept);
            File.Move(tempPath, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(tempPath); } catch { }
            throw;
        }

        return (false, true, linesDeleted, linesKeptUnparseable);
    }

    /// <summary>Ambil `start` satu baris JSONL; null bila JSON rusak atau `start` tidak valid.</summary>
    private static DateTimeOffset? TryParseStart(string jsonLine)
    {
        try
        {
            using var doc = JsonDocument.Parse(jsonLine);
            if (!doc.RootElement.TryGetProperty("start", out var startProp)
                || startProp.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            return DateTimeOffset.TryParse(startProp.GetString(), out var start) ? start : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _writeGate.Dispose();
    }
}

/// <summary>Hasil satu sweep prune JSONL (lihat PruneOlderThanAsync).</summary>
public sealed record JsonlPruneResult(int FilesDeleted, int FilesRewritten, int LinesDeleted, int LinesKeptUnparseable);
