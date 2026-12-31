using System.Globalization;
using System.Text.Json;

namespace WorkPulse.Service.Uploader;

/// <summary>Checkpoint satu tanggal: posisi baca berikutnya + kunci baris terakhir.</summary>
public sealed record DateCursor(long OffsetBytes, string? LastLineKey);

/// <summary>
/// Checkpoint upload: offset PER TANGGAL. Satu tanggal bisa terus bertambah
/// lama setelah harinya lewat — interval yang dimulai kemarin dan ditutup
/// hari ini ditulis Service ke berkas kemarin — jadi cursor tunggal
/// (satu tanggal + satu offset) tidak cukup dan akan kehilangan baris.
/// </summary>
public sealed record UploadCursor(Dictionary<string, DateCursor> Offsets)
{
    public static UploadCursor Empty() => new(new Dictionary<string, DateCursor>());

    public DateCursor ForDate(DateOnly date)
        => Offsets.TryGetValue(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), out var cursor)
            ? cursor
            : new DateCursor(0, null);

    public UploadCursor WithDate(DateOnly date, DateCursor cursor)
    {
        var copy = new Dictionary<string, DateCursor>(Offsets)
        {
            [date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)] = cursor,
        };
        return this with { Offsets = copy };
    }

    /// <summary>Buang entri tanggal yang berkasnya sudah tidak ada.</summary>
    public UploadCursor PruneTo(IEnumerable<DateOnly> existingDates)
    {
        var keep = new HashSet<string>(existingDates.Select(d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
        var copy = Offsets.Where(kv => keep.Contains(kv.Key))
            .ToDictionary(kv => kv.Key, kv => kv.Value);
        return this with { Offsets = copy };
    }
}

/// <summary>
/// Penyimpan checkpoint upload. Ditulis atomik (temp → flush → rename)
/// supaya crash di tengah tulis tidak merobek checkpoint.
/// Cursor yang hilang atau korup = mulai dari awal (at-least-once;
/// dedupe server menyerap kirim ulang).
/// </summary>
public sealed class UploadCursorStore
{
    private readonly string _path;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = false,
    };

    public UploadCursorStore(string path)
    {
        _path = path ?? throw new ArgumentNullException(nameof(path));
    }

    public UploadCursor? Load()
    {
        if (!File.Exists(_path))
        {
            return null;
        }

        try
        {
            var text = File.ReadAllText(_path);
            return JsonSerializer.Deserialize<UploadCursor>(text, JsonOptions);
        }
        catch (Exception ex) when (ex is IOException or JsonException or NotSupportedException)
        {
            // Checkpoint korup: mulai dari awal, jangan crash Service.
            return null;
        }
    }

    public void Save(UploadCursor cursor)
    {
        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var text = JsonSerializer.Serialize(cursor, JsonOptions);
        var tempPath = _path + ".tmp";
        File.WriteAllText(tempPath, text);
        File.Move(tempPath, _path, overwrite: true);
    }
}
