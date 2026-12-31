using System.Globalization;
using System.Text;
using System.Text.Json;

namespace WorkPulse.Service.Uploader;

/// <summary>
/// Satu baris JSONL lengkap yang dibaca dari ekor berkas.
/// </summary>
/// <param name="Text">Isi baris (tanpa newline).</param>
/// <param name="ByteLengthIncludingNewline">Panjang byte baris ini termasuk '\n'.</param>
/// <param name="Key">Kunci dedupe (start|end|state|app|title), atau null
/// kalau baris bukan JSON valid.</param>
public sealed record TailLine(string Text, long ByteLengthIncludingNewline, string? Key);

/// <summary>
/// Pembaca ekor berkas JSONL: membaca baris-barus baru mulai dari offset.
/// Hanya baris LENGKAP (diakhiri '\n') yang dikembalikan — baris terakhir
/// yang belum punya newline dianggap belum selesai ditulis Service dan
/// ditahan untuk siklus berikutnya.
/// </summary>
public sealed class JsonlTailReader
{
    /// <summary>
    /// Membaca baris baru dari <paramref name="path"/> mulai
    /// <paramref name="offsetBytes"/> (byte berikutnya yang belum dibaca).
    /// </summary>
    /// <param name="needsReset">True kalau berkas lebih pendek dari offset
    /// (rollover/pemotongan tak terduga) — pemanggil harus reset offset ke 0
    /// dan baca ulang dari awal.</param>
    /// <returns>Baris lengkap, offset baru, kunci baris terakhir, apakah perlu
    /// reset, dan jumlah byte fragmen akhir yang ditahan (baris belum selesai).</returns>
    public (List<TailLine> Lines, long NewOffset, string? LastLineKey, bool NeedsReset, long PartialBytesHeld) ReadNewLines(
        string path, long offsetBytes)
    {
        if (!File.Exists(path))
        {
            return ([], 0, null, false, 0);
        }

        using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
            4096, FileOptions.SequentialScan);
        if (stream.Length < offsetBytes)
        {
            return ([], 0, null, true, 0);
        }

        stream.Seek(offsetBytes, SeekOrigin.Begin);
        var remaining = stream.Length - offsetBytes;
        if (remaining == 0)
        {
            return ([], offsetBytes, null, false, 0);
        }

        var buffer = new byte[remaining];
        var read = 0;
        while (read < buffer.Length)
        {
            var n = stream.Read(buffer, read, buffer.Length - read);
            if (n == 0)
            {
                break;
            }

            read += n;
        }

        var text = Encoding.UTF8.GetString(buffer, 0, read);
        var segments = text.Split('\n');
        // Segmen terakhir tanpa '\n' penutup = baris belum selesai ditulis.
        var completeCount = segments.Length - 1;

        var lines = new List<TailLine>(completeCount);
        var offset = offsetBytes;
        string? lastKey = null;
        for (var i = 0; i < completeCount; i++)
        {
            var segment = segments[i];
            // Baris ditulis Service selalu diakhiri '\n' saja (LF).
            var lineText = segment.EndsWith('\r') ? segment[..^1] : segment;
            var byteLength = Encoding.UTF8.GetByteCount(segment) + 1; // + '\n'
            var key = ComputeLineKey(lineText);
            lines.Add(new TailLine(lineText, byteLength, key));
            offset += byteLength;
            lastKey = key ?? lastKey;
        }

        var partialBytesHeld = read - (offset - offsetBytes);
        return (lines, offset, lastKey, false, partialBytesHeld);
    }

    /// <summary>
    /// Kunci dedupe, sama dengan UNIQUE constraint server:
    /// start|end|state|app|title. Null kalau baris bukan JSON valid.
    /// </summary>
    public static string? ComputeLineKey(string lineText)
    {
        try
        {
            using var doc = JsonDocument.Parse(lineText);
            var root = doc.RootElement;
            string Field(string name) => root.TryGetProperty(name, out var p) ? p.ToString() : string.Empty;
            return string.Join("|",
                Field("start"), Field("end"), Field("state"), Field("app"), Field("title"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Validasi cursor saat dimuat dari disk: baca baris lengkap terakhir
    /// SEBELUM offset dan cocokkan kuncinya dengan <paramref name="expectedKey"/>.
    /// False kalau tidak cocok / tidak bisa dibaca — pemanggil harus reset ke 0.
    /// </summary>
    public bool ValidateCursor(string path, long offsetBytes, string? expectedKey)
    {
        if (offsetBytes <= 0 || expectedKey is null || !File.Exists(path))
        {
            return offsetBytes <= 0;
        }

        try
        {
            using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                4096, FileOptions.SequentialScan);
            if (stream.Length < offsetBytes)
            {
                return false;
            }

            var buffer = new byte[offsetBytes];
            var read = 0;
            while (read < buffer.Length)
            {
                var n = stream.Read(buffer, read, buffer.Length - read);
                if (n == 0)
                {
                    break;
                }

                read += n;
            }

            var text = Encoding.UTF8.GetString(buffer, 0, read);
            var segments = text.Split('\n');
            // Segmen terakhir sebelum offset adalah baris lengkap terakhir
            // (offset selalu menunjuk tepat setelah sebuah '\n').
            var lastComplete = segments.Length >= 2 ? segments[^2] : null;
            if (lastComplete is null)
            {
                return false;
            }

            var lineText = lastComplete.EndsWith('\r') ? lastComplete[..^1] : lastComplete;
            return string.Equals(ComputeLineKey(lineText), expectedKey, StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Akhir interval terakhir yang tertulis di JSONL: baca ekor file
    /// <c>activity_*.jsonl</c> terbaru di <paramref name="dataDirectory"/>
    /// dan kembalikan field "end" baris lengkap terakhirnya.
    /// Dipakai ShutdownEventLogFallback sebagai batas bawah pencarian Event Log:
    /// shutdown yang dicari terjadi setelah record terakhir, bukan setelah
    /// Service start (nilai lama, _stateStart, membuat query tidak pernah cocok).
    /// Null bila tidak ada file, file kosong, atau tidak ada baris yang bisa diparse.
    /// </summary>
    public DateTimeOffset? GetLastRecordEndTime(string dataDirectory)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory) || !Directory.Exists(dataDirectory))
        {
            return null;
        }

        string? latestPath = null;
        var latestDate = DateOnly.MinValue;
        foreach (var file in Directory.EnumerateFiles(dataDirectory, "activity_*.jsonl"))
        {
            // Pola yang sama dengan WorkPulseUploader.ListDataDates: nama file
            // tanpa ekstensi "activity_yyyy-MM-dd".
            var name = Path.GetFileNameWithoutExtension(file);
            if (name.Length == "activity_".Length + 10
                && DateOnly.TryParseExact(name["activity_".Length..], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                && date > latestDate)
            {
                latestDate = date;
                latestPath = file;
            }
        }

        if (latestPath is null)
        {
            return null;
        }

        return ReadLastRecordEnd(latestPath);
    }

    /// <summary>
    /// Baca field "end" baris lengkap terakhir dari satu file JSONL (ekor ≤64 KiB).
    /// Baris terakhir tanpa '\n' penutup dianggap belum selesai ditulis dan dilewati;
    /// baris korup (bukan JSON / tanpa field "end") dilewati mundur ke baris
    /// lengkap sebelumnya yang bisa diparse.
    /// </summary>
    private static DateTimeOffset? ReadLastRecordEnd(string path)
    {
        const int maxTailBytes = 64 * 1024;
        try
        {
            using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                4096, FileOptions.SequentialScan);
            if (stream.Length == 0)
            {
                return null;
            }

            var tailLength = (int)Math.Min(stream.Length, maxTailBytes);
            stream.Seek(stream.Length - tailLength, SeekOrigin.Begin);
            var buffer = new byte[tailLength];
            var read = 0;
            while (read < buffer.Length)
            {
                var n = stream.Read(buffer, read, buffer.Length - read);
                if (n == 0)
                {
                    break;
                }

                read += n;
            }

            var text = Encoding.UTF8.GetString(buffer, 0, read);
            var segments = text.Split('\n');
            // Segmen terakhir adalah baris lengkap hanya bila teks diakhiri '\n'
            // (segmen kosong setelahnya); bila tidak, segmen terakhir adalah
            // baris parsial. Dalam kedua kasus baris lengkap terakhir ada di
            // indeks Length-2 (atau tidak ada bila hanya satu segmen parsial).
            for (var i = segments.Length - 2; i >= 0; i--)
            {
                var lineText = segments[i].EndsWith('\r') ? segments[i][..^1] : segments[i];
                if (string.IsNullOrWhiteSpace(lineText))
                {
                    continue;
                }

                var end = ParseEndField(lineText);
                if (end is not null)
                {
                    return end;
                }
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static DateTimeOffset? ParseEndField(string lineText)
    {
        try
        {
            using var doc = JsonDocument.Parse(lineText);
            if (doc.RootElement.TryGetProperty("end", out var endProp)
                && endProp.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(endProp.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var end))
            {
                return end;
            }

            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
