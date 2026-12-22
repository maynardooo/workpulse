using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MonitoringKantor.Service.Configuration;

namespace MonitoringKantor.Service.Storage;

/// <summary>
/// Service untuk retensi file JSON harian berdasarkan nama tanggal.
/// </summary>
public sealed class ReportRetentionService : IHostedService, IDisposable
{
    private readonly string _dataDirectory;
    private readonly ILogger<ReportRetentionService> _logger;
    private readonly RetentionOptions _options;
    private Timer? _timer;

    public ReportRetentionService(string dataDirectory, IOptions<RetentionOptions> options, ILogger<ReportRetentionService> logger)
    {
        _dataDirectory = string.IsNullOrWhiteSpace(dataDirectory) ? throw new ArgumentException("Folder data wajib diisi.", nameof(dataDirectory)) : dataDirectory;
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_options.Enabled)
        {
            _logger.LogInformation("Retensi file dinonaktifkan.");
            return Task.CompletedTask;
        }

        _ = Task.Run(() => EvaluateAsync(cancellationToken), CancellationToken.None);
        _timer = new Timer(_ => { _ = EvaluateAsync(CancellationToken.None); }, null, TimeSpan.FromMinutes(5), TimeSpan.FromHours(12));
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _timer?.Change(Timeout.Infinite, 0);
        return Task.CompletedTask;
    }

    private async Task EvaluateAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Yield();
            var today = DateTimeOffset.UtcNow.Date;
            if (!Directory.Exists(_dataDirectory))
            {
                return;
            }

            var files = Directory.EnumerateFiles(_dataDirectory, "*.json");
            var removed = new List<string>();
            foreach (var file in files)
            {
                if (!TryParseDateFromName(Path.GetFileName(file), out var date))
                {
                    continue;
                }

                if (date.Date == today)
                {
                    continue;
                }

                var age = today - date.Date;
                if (age.TotalDays > _options.RetentionDays)
                {
                    try
                    {
                        File.Delete(file);
                        removed.Add(file);
                    }
                    catch (IOException ex)
                    {
                        _logger.LogWarning(ex, "Gagal menghapus file retensi: {File}", file);
                    }
                }
            }

            if (removed.Count > 0)
            {
                _logger.LogInformation("Retensi: {Count} file dihapus dari {Directory} (retention {Days} hari)", removed.Count, _dataDirectory, _options.RetentionDays);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Gagal mengevaluasi retensi file di {Directory}", _dataDirectory);
        }
    }

    private static bool TryParseDateFromName(string fileName, out DateTimeOffset date)
    {
        var name = Path.GetFileNameWithoutExtension(fileName);
        if (DateTimeOffset.TryParse(name, out date))
        {
            return true;
        }

        date = default;
        return false;
    }

    public void Dispose()
    {
        _timer?.Dispose();
    }
}
