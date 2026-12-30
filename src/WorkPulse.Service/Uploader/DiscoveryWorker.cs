using System.Net;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WorkPulse.Service.Configuration;

namespace WorkPulse.Service.Uploader;

/// <summary>
/// Hosted service discovery: mengumumkan client ini di LAN setiap interval,
/// supaya server menemukannya tanpa pendaftaran dulu. Jalan terpisah dari
/// uploader — client yang belum terdaftar tetap mengumumkan dirinya.
/// Tidak pernah menjatuhkan Service: semua exception ditangkap per iterasi.
/// </summary>
public sealed class DiscoveryWorker : BackgroundService
{
    private readonly DiscoveryOptions _options;
    private readonly DiscoveryAnnouncer _announcer;
    private readonly UploaderOptions _uploaderOptions;
    private readonly ILogger<DiscoveryWorker> _logger;
    private readonly Func<int, IReadOnlyList<IPEndPoint>>? _targetsProvider;
    private readonly Func<bool> _isSupportedPlatform;

    public DiscoveryWorker(
        IOptions<DiscoveryOptions> options,
        DiscoveryAnnouncer announcer,
        IOptions<UploaderOptions> uploaderOptions,
        ILogger<DiscoveryWorker> logger,
        Func<int, IReadOnlyList<IPEndPoint>>? targetsProvider = null,
        Func<bool>? platformCheck = null)
    {
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _announcer = announcer ?? throw new ArgumentNullException(nameof(announcer));
        _uploaderOptions = uploaderOptions?.Value ?? throw new ArgumentNullException(nameof(uploaderOptions));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _targetsProvider = targetsProvider;
        // Produksi: hanya Windows. Tes di Linux menginjeksi () => true.
        _isSupportedPlatform = platformCheck ?? OperatingSystem.IsWindows;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_isSupportedPlatform())
        {
            _logger.LogWarning("Discovery hanya jalan di Windows; nonaktif di OS ini.");
            return;
        }

        if (!_options.Enabled)
        {
            _logger.LogInformation("Discovery nonaktif (Discovery:Enabled=false).");
            return;
        }

        _logger.LogInformation("Discovery aktif: broadcast UDP port {Port} tiap {Interval} detik.",
            _options.Port, _options.IntervalSeconds);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var targets = _targetsProvider is not null
                    ? _targetsProvider(_options.Port)
                    : DiscoveryAnnouncer.GetBroadcastTargets(_options.Port);
                var uploaderEnabled = _uploaderOptions.Enabled
                    && !string.IsNullOrWhiteSpace(_uploaderOptions.ClientId)
                    && !string.IsNullOrWhiteSpace(_uploaderOptions.ServerBaseUrl);
                await _announcer.AnnounceOnceAsync(targets, uploaderEnabled, stoppingToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                // Jangan pernah biarkan discovery menjatuhkan Service.
                _logger.LogError(ex, "Siklus discovery gagal tak terduga; coba lagi {Interval} detik lagi.",
                    _options.IntervalSeconds);
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(_options.IntervalSeconds), stoppingToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
