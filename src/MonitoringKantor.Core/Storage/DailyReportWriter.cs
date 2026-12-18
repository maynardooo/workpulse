using MonitoringKantor.Core.Domain;

namespace MonitoringKantor.Core.Storage;

public sealed class DailyReportWriter : IDailyReportStore, IDisposable
{
    private readonly string _outputDirectory;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _disposed;

    public DailyReportWriter(string outputDirectory)
    {
        if (string.IsNullOrWhiteSpace(outputDirectory)) throw new ArgumentException("Folder output wajib diisi.", nameof(outputDirectory));
        _outputDirectory = Path.GetFullPath(outputDirectory);
    }

    public async Task WriteAsync(DailyActivityReport report, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        DailyReportValidator.ValidateAndThrow(report);
        var path = Path.Combine(_outputDirectory, $"{report.Date:yyyy-MM-dd}.json");
        var tempPath = Path.Combine(_outputDirectory, $".{report.Date:yyyy-MM-dd}.{Guid.NewGuid():N}.tmp");
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(_outputDirectory);
            var json = DailyReportSerializer.Serialize(report);
            await using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(json), cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            File.Move(tempPath, path, overwrite: true);
        }
        catch (OperationCanceledException)
        {
            Cleanup(tempPath, null);
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Cleanup(tempPath, ex);
            throw new IOException($"Gagal menulis laporan {report.Date:yyyy-MM-dd} ke '{path}'.", ex);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static void Cleanup(string tempPath, Exception? original)
    {
        if (!File.Exists(tempPath)) return;
        try { File.Delete(tempPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (original is not null) throw new AggregateException($"Gagal membersihkan file sementara '{tempPath}' setelah error penulisan.", original, ex);
            throw new IOException($"Gagal membersihkan file sementara '{tempPath}' setelah pembatalan.", ex);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _gate.Dispose();
        _disposed = true;
    }
}
