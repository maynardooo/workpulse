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
    void Dispose();
}

/// <summary>
/// Penulis JSONL yang append satu baris JSON per transisi state.
/// Setiap baris di-flush segera (WriteThrough) untuk ketahanan mati listrik.
/// Tidak ada rollover tengah malam — file harian ditulis seiring transisi terjadi.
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
        ObjectDisposedException.ThrowIf(_disposed, this);

        var line = JsonSerializer.Serialize(transition, _jsonOptions);
        var date = transition.Start.Date;
        var path = Path.Combine(_outputDirectory, $"activity_{date:yyyy-MM-dd}.jsonl");

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(_outputDirectory);
            // Append dengan WriteThrough agar data selamat saat mati listrik mendadak.
            await using var stream = new FileStream(
                path, FileMode.Append, FileAccess.Write, FileShare.Read,
                4096, FileOptions.Asynchronous | FileOptions.WriteThrough);
            var bytes = System.Text.Encoding.UTF8.GetBytes(line + "\n");
            await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            stream.Flush(flushToDisk: true);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException(
                $"Gagal menulis transisi state ke '{path}'.", ex);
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