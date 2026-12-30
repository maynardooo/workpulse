using System.Net.Sockets;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using WorkPulse.Server.Storage;

namespace WorkPulse.Server.Services;

/// <summary>
/// Opsi discovery server: port UDP listener + aktif/tidak.
/// </summary>
public sealed record DiscoveryOptions(int Port = 5198, bool Enabled = true);

/// <summary>
/// Listener discovery LAN: menerima pengumuman UDP broadcast dari client
/// WorkPulse dan mencatatnya di tabel discovered_clients (SQLite).
/// Datagram yang tidak valid diabaikan diam-diam. Kalau port UDP tidak bisa
/// dibuka (mis. sudah dipakai instance lain), listener mencatat Warning dan
/// nonaktif — server HTTP tetap jalan, discovery saja yang mati.
/// </summary>
public sealed class DiscoveryListener : BackgroundService
{
    private readonly SqliteStorage _sqlite;
    private readonly ILogger<DiscoveryListener> _logger;
    private readonly DiscoveryOptions _options;

    public DiscoveryListener(
        SqliteStorage sqlite,
        ILogger<DiscoveryListener> logger,
        DiscoveryOptions? options = null)
    {
        _sqlite = sqlite ?? throw new ArgumentNullException(nameof(sqlite));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _options = options ?? new DiscoveryOptions();
    }

    /// <summary>Port UDP yang benar-benar ter-bind (0 kalau belum jalan).</summary>
    public int BoundPort { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            _logger.LogInformation("Discovery nonaktif (WORKPULSE_DISCOVERY_ENABLED=false).");
            return;
        }

        UdpClient udp;
        try
        {
            udp = new UdpClient(_options.Port);
            BoundPort = ((System.Net.IPEndPoint)udp.Client.LocalEndPoint!).Port;
        }
        catch (SocketException ex)
        {
            _logger.LogWarning(ex,
                "Discovery UDP port {Port} tidak bisa dibuka (mungkin sudah dipakai); discovery nonaktif, server tetap jalan.",
                _options.Port);
            return;
        }

        _logger.LogInformation("Discovery aktif: mendengarkan UDP port {Port}.", BoundPort);

        using (udp)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                UdpReceiveResult result;
                try
                {
                    result = await udp.ReceiveAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Discovery: receive gagal.");
                    continue;
                }

                Handle(result.Buffer, result.RemoteEndPoint.Address.ToString());
            }
        }
    }

    private void Handle(byte[] datagram, string sourceIp)
    {
        if (!DiscoveryAnnouncement.TryParse(datagram, out var announcement) || announcement is null)
        {
            _logger.LogDebug("Discovery: datagram tidak valid dari {SourceIp}, diabaikan.", sourceIp);
            return;
        }

        try
        {
            _sqlite.UpsertDiscovered(
                announcement.ClientId,
                announcement.Hostname,
                sourceIp,
                announcement.Version);
            _logger.LogDebug("Discovery: {Hostname} ({ClientId}) dari {SourceIp}.",
                announcement.Hostname, announcement.ClientId, sourceIp);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Discovery: gagal mencatat {ClientId}.", announcement.ClientId);
        }
    }
}
