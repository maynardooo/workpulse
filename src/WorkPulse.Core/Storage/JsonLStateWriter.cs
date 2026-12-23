using System.Text;
using System.Text.Json;
using WorkPulse.Core.Domain;

namespace WorkPulse.Core.Storage;

/// <summary>
/// Interface untuk penulis JSONL state transition: satu baris JSON per transisi,
/// ditulis (append) segera saat transisi terjadi.
/// </summary>
public interface IJsonLStateWriter
{
    Task WriteTransitionAsync(StateTransition transition, CancellationToken cancellationToken = default);
    Task WriteTransitionsAsync(IReadOnlyList<StateTransition> transitions, CancellationToken cancellationToken = default);
    void Dispose();
}

/// <summary>
/// Penulis JSONL yang append satu baris JSON per transisi state.
/// Setiap baris di-flush segera (WriteThrough) untuk ketahanan mati listrik.
/// Tidak ada rollover tengah malam — file harian ditulis seiring transisi terjadi.
/// Mendukung penulisan batch atomik untuk shutdown (interval terakhir + marker shutdown).
/// </summary>
public sealed class JsonLStateWriter : IJsonLStateWriter, IDisposable
{
    private readonly string _outputDirectory;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly JsonSerializerOptions _jsonOptions;
    private bool _disposed;

    public JsonLStateWriter(string outputDirectory)
    {
        if (string.IsNullOrWhiteSpace(outputDirectory))
            throw new ArgumentException("Folder output wajib diisi.", nameof(outputDirectory));
        _outputDirectory = Path.GetFullPath(outputDirectory);

        _jsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = false,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) }
        };
    }

    /// <inheritdoc />
    public async Task WriteTransitionAsync(StateTransition transition, CancellationToken cancellationToken = default)
    {
        await WriteTransitionsAsync(new[] { transition }, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <summary>
    /// Menulis beberapa transisi secara atomik per hari (satu operasi file per hari).
    /// Digunakan untuk shutdown: interval terakhir + marker shutdown ditulis atomik per file hari.
    /// Mendukung batch yang melewati tengah malam dengan menulis ke file hari yang bersangkutan.
    /// </summary>
    public async Task WriteTransitionsAsync(IReadOnlyList<StateTransition> transitions, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (transitions == null || transitions.Count == 0) return;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Kelompokkan transisi per tanggal
            var groups = transitions
                .GroupBy(t => t.Start.Date)
                .OrderBy(g => g.Key)
                .ToList();

            foreach (var group in groups)
            {
                var date = group.Key;
                var lines = new StringBuilder();
                foreach (var t in group)
                {
                    var line = JsonSerializer.Serialize(t, _jsonOptions);
                    lines.Append(line).Append('\n');
                }

                var path = Path.Combine(_outputDirectory, $"activity_{date:yyyy-MM-dd}.jsonl");

                Directory.CreateDirectory(_outputDirectory);
                await using var stream = new FileStream(
                    path, FileMode.Append, FileAccess.Write, FileShare.Read,
                    4096, FileOptions.Asynchronous | FileOptions.WriteThrough);
                var bytes = System.Text.Encoding.UTF8.GetBytes(lines.ToString());
                await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var firstDate = transitions[0].Start.Date;
            var path = Path.Combine(_outputDirectory, $"activity_{firstDate:yyyy-MM-dd}.jsonl");
            throw new IOException($"Gagal menulis transisi state ke '{path}'.", ex);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _gate.Dispose();
    }
}