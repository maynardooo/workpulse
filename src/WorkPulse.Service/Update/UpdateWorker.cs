using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace WorkPulse.Service.Update;

/// <summary>
/// Hosted service update Agent: menguras antrean penanda update dari
/// <see cref="ClientUpdateService"/> tiap <c>CheckIntervalSeconds</c>.
///
/// Dipisah dari <c>LiveStateWorker</c> (bukan pemicu dari sana) dengan dua
/// alasan: (1) satu siklus update bisa memakan waktu sampai 60+ detik
/// (stop Agent, tukar file, tunggu heartbeat) — bila dijalankan di dalam
/// loop live-state, pengiriman status 2 detik akan tersendat selama itu;
/// (2) alur update bisa diuji sendiri tanpa HTTP/config, cukup dengan
/// <c>NotifyUpdateAvailable</c> + <c>CheckPendingUpdateAsync</c>.
/// </summary>
public sealed class UpdateWorker : BackgroundService
{
    private readonly UpdateOptions _options;
    private readonly ClientUpdateService _updateService;
    private readonly ILogger<UpdateWorker> _logger;
    private readonly Func<bool> _isSupportedPlatform;

    public UpdateWorker(
        IOptions<UpdateOptions> options,
        ClientUpdateService updateService,
        ILogger<UpdateWorker> logger,
        Func<bool>? platformCheck = null)
    {
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _updateService = updateService ?? throw new ArgumentNullException(nameof(updateService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        // Produksi: hanya Windows (token DPAPI + peluncuran Agent).
        // Tes di Linux menginjeksi () => true.
        _isSupportedPlatform = platformCheck ?? OperatingSystem.IsWindows;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_isSupportedPlatform())
        {
            _logger.LogWarning("Update Agent hanya jalan di Windows; nonaktif di OS ini.");
            return;
        }

        if (!_options.Enabled)
        {
            _logger.LogInformation("Update Agent nonaktif (Update:Enabled=false).");
            return;
        }

        _logger.LogInformation(
            "Update Agent aktif: memeriksa antrean update tiap {Interval} detik.",
            _options.CheckIntervalSeconds);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _updateService.CheckPendingUpdateAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Siklus update Agent gagal tak terduga; jeda {Interval} detik.", _options.CheckIntervalSeconds);
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(_options.CheckIntervalSeconds), stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
