using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WorkPulse.Service.Configuration;

namespace WorkPulse.Service.Uploader;

/// <summary>
/// Hosted service uploader: loop UploadOnceAsync dengan cadence/backoff.
/// Tidak pernah menjatuhkan Service: semua exception ditangkap per iterasi.
/// </summary>
public sealed class UploaderWorker : BackgroundService
{
    private readonly UploaderOptions _options;
    private readonly WorkPulseUploader _uploader;
    private readonly ILogger<UploaderWorker> _logger;
    private bool _notConfiguredLogged;

    public UploaderWorker(
        IOptions<UploaderOptions> options,
        WorkPulseUploader uploader,
        ILogger<UploaderWorker> logger)
    {
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _uploader = uploader ?? throw new ArgumentNullException(nameof(uploader));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            _logger.LogWarning("Uploader hanya jalan di Windows; nonaktif di OS ini.");
            return;
        }

        if (!_options.Enabled)
        {
            _logger.LogInformation("Uploader nonaktif (Uploader:Enabled=false). Service tetap merekam lokal.");
            return;
        }

        _logger.LogInformation("Uploader aktif: {BaseUrl}, client {ClientId}, cadence {Cadence}s.",
            _options.ServerBaseUrl, _options.ClientId, _options.CadenceSeconds);

        while (!stoppingToken.IsCancellationRequested)
        {
            UploadCycleResult result;
            try
            {
                result = await _uploader.UploadOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Jangan pernah biarkan uploader menjatuhkan Service.
                _logger.LogError(ex, "Siklus upload gagal tak terduga; backoff 60 detik.");
                result = new UploadCycleResult(UploadCycleOutcome.BackedOff, TimeSpan.FromSeconds(60), 0,
                    "Exception tak terduga.");
            }

            if (result.Outcome is UploadCycleOutcome.NotConfigured && !_notConfiguredLogged)
            {
                _logger.LogWarning("Uploader belum dikonfigurasi ({Detail}). Jalankan pendaftaran, lalu restart Service.", result.Detail);
                _notConfiguredLogged = true;
                return;
            }

            if (result.Outcome is UploadCycleOutcome.AuthProblem)
            {
                _logger.LogWarning("Uploader: token bermasalah ({Detail}). Perbaiki pendaftaran.", result.Detail);
            }

            try
            {
                await Task.Delay(result.NextDelay, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
