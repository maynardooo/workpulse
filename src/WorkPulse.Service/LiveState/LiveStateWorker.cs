using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WorkPulse.Service.Configuration;

namespace WorkPulse.Service.LiveState;

/// <summary>
/// Hosted service live-state: loop SendCycleAsync dengan jeda dari reporter
/// (interval dari server, default 2000 ms). Tidak pernah menjatuhkan Service.
/// </summary>
public sealed class LiveStateWorker : BackgroundService
{
    private readonly LiveStateOptions _options;
    private readonly LiveStateReporter _reporter;
    private readonly ILogger<LiveStateWorker> _logger;
    private readonly Func<bool> _isSupportedPlatform;

    public LiveStateWorker(
        IOptions<LiveStateOptions> options,
        LiveStateReporter reporter,
        ILogger<LiveStateWorker> logger,
        Func<bool>? platformCheck = null)
    {
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _reporter = reporter ?? throw new ArgumentNullException(nameof(reporter));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        // Produksi: hanya Windows (token DPAPI). Tes di Linux menginjeksi () => true.
        _isSupportedPlatform = platformCheck ?? OperatingSystem.IsWindows;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_isSupportedPlatform())
        {
            _logger.LogWarning("Live state hanya jalan di Windows; nonaktif di OS ini.");
            return;
        }

        if (!_options.Enabled)
        {
            _logger.LogInformation("Live state nonaktif (LiveState:Enabled=false).");
            return;
        }

        if (!_reporter.IsConfigured)
        {
            _logger.LogWarning("Live state belum dikonfigurasi (ServerBaseUrl / ClientId kosong). Jalankan pendaftaran, lalu restart Service.");
            return;
        }

        _logger.LogInformation("Live state aktif: kirim status saat ini tiap {IntervalMs} ms (interval diatur server).", _reporter.CurrentIntervalMs);

        while (!stoppingToken.IsCancellationRequested)
        {
            TimeSpan delay;
            try
            {
                delay = await _reporter.SendCycleAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Siklus live state gagal tak terduga; jeda 5 detik.");
                delay = TimeSpan.FromSeconds(5);
            }

            try
            {
                await Task.Delay(delay, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
