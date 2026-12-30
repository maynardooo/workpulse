using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;

namespace WorkPulse.Service.Uploader;

/// <summary>
/// Pengirim pengumuman discovery: membangun datagram dari identitas client
/// dan mengirimnya lewat UDP ke alamat broadcast tiap interface LAN yang
/// layak. Tidak menyimpan state; satu siklus = satu pengiriman.
/// </summary>
public sealed class DiscoveryAnnouncer
{
    private readonly ClientIdentityStore _identity;
    private readonly ILogger<DiscoveryAnnouncer> _logger;

    public DiscoveryAnnouncer(ClientIdentityStore identity, ILogger<DiscoveryAnnouncer> logger)
    {
        _identity = identity ?? throw new ArgumentNullException(nameof(identity));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Satu siklus pengumuman ke daftar target yang diberikan. Setiap target
    /// yang gagal dikirim hanya dicatat (Debug) — tidak menggagalkan target lain.
    /// </summary>
    public async Task AnnounceOnceAsync(
        IEnumerable<IPEndPoint> targets,
        bool uploaderEnabled,
        CancellationToken ct = default)
    {
        var announcement = new DiscoveryAnnouncement(
            ProtocolVersion: 1,
            ClientId: _identity.GetOrCreate(),
            Hostname: Environment.MachineName,
            Version: typeof(DiscoveryAnnouncer).Assembly.GetName().Version?.ToString() ?? "unknown",
            UploaderEnabled: uploaderEnabled);
        var bytes = System.Text.Encoding.UTF8.GetBytes(announcement.ToJson());

        using var udp = new UdpClient { EnableBroadcast = true };
        foreach (var target in targets)
        {
            try
            {
                await udp.SendAsync(bytes, bytes.Length, target).WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Discovery: gagal kirim ke {Target}.", target);
            }
        }
    }

    /// <summary>
    /// Alamat broadcast tiap interface LAN yang layak, dari interface nyata
    /// mesin ini. Dipakai worker di produksi.
    /// </summary>
    public static IReadOnlyList<IPEndPoint> GetBroadcastTargets(int port) =>
        GetBroadcastTargets(
            NetworkInterface.GetAllNetworkInterfaces().SelectMany(ToInfos),
            port);

    /// <summary>
    /// Versi yang bisa diuji: hitung target dari daftar interface yang diberikan.
    /// Aturan: interface harus Up, bukan loopback, bukan Tailscale (nama atau
    /// deskripsi mengandung "tailscale" — tailnet bukan LAN kantor/rumah),
    /// dan punya alamat IPv4 unicast.
    /// </summary>
    public static IReadOnlyList<IPEndPoint> GetBroadcastTargets(
        IEnumerable<DiscoveryNetworkInfo> infos,
        int port)
    {
        var targets = new List<IPEndPoint>();
        foreach (var info in infos)
        {
            if (info.Status != OperationalStatus.Up)
            {
                continue;
            }

            if (info.Name.Contains("tailscale", StringComparison.OrdinalIgnoreCase)
                || info.Description.Contains("tailscale", StringComparison.OrdinalIgnoreCase)
                || info.Name.Contains("loopback", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var broadcast = ComputeBroadcast(info.Address, info.Mask);
            if (broadcast is null)
            {
                continue;
            }

            var endpoint = new IPEndPoint(broadcast, port);
            if (!targets.Contains(endpoint))
            {
                targets.Add(endpoint);
            }
        }

        return targets;
    }

    private static IEnumerable<DiscoveryNetworkInfo> ToInfos(NetworkInterface nic)
    {
        var ipProps = nic.GetIPProperties();
        foreach (var unicast in ipProps.UnicastAddresses)
        {
            if (unicast.Address.AddressFamily != AddressFamily.InterNetwork)
            {
                continue;
            }

            yield return new DiscoveryNetworkInfo(
                nic.Name,
                nic.Description,
                nic.OperationalStatus,
                unicast.Address,
                unicast.IPv4Mask);
        }
    }

    /// <summary>Alamat broadcast dari alamat + netmask IPv4 (mis. .108/24 → .255).</summary>
    internal static IPAddress? ComputeBroadcast(IPAddress address, IPAddress mask)
    {
        var addrBytes = address.GetAddressBytes();
        var maskBytes = mask.GetAddressBytes();
        if (addrBytes.Length != 4 || maskBytes.Length != 4)
        {
            return null;
        }

        var broadcastBytes = new byte[4];
        for (var i = 0; i < 4; i++)
        {
            broadcastBytes[i] = (byte)(addrBytes[i] | (byte)~maskBytes[i]);
        }

        return new IPAddress(broadcastBytes);
    }
}

/// <summary>Info minimal satu alamat IPv4 sebuah interface (untuk pengujian).</summary>
public sealed record DiscoveryNetworkInfo(
    string Name,
    string Description,
    OperationalStatus Status,
    IPAddress Address,
    IPAddress Mask);
