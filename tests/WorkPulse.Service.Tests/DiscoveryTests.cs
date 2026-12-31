using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WorkPulse.Service.Configuration;
using WorkPulse.Service.Uploader;
using Xunit;

namespace WorkPulse.Service.Tests;

public sealed class DiscoveryTests : IDisposable
{
    private readonly List<string> _tempDirs = new();

    public void Dispose()
    {
        foreach (var dir in _tempDirs)
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wpd-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private sealed class NullScope : IDisposable
    {
        public static readonly NullScope Instance = new();
        public void Dispose()
        {
        }
    }

    private sealed class NullLogger<T> : ILogger<T>
    {
        public static readonly NullLogger<T> Instance = new();
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;
        public bool IsEnabled(LogLevel logLevel) => false;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly object _lock = new();
        private readonly List<string> _messages = new();

        // Snapshot di bawah lock: worker mencatat log di thread lain
        // sementara tes meng-enumerasi Messages (Any/Contains).
        public List<string> Messages
        {
            get
            {
                lock (_lock)
                {
                    return new List<string>(_messages);
                }
            }
        }

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_lock)
            {
                _messages.Add(formatter(state, exception));
            }
        }
    }

    // Vektor uji yang SAMA dengan tes server (DiscoveryTests di WorkPulse.Server.Tests).
    // Format datagram dijaga tetap sama di kedua sisi; ubah keduanya.
    private const string SharedValidJson =
        "{\"protocol_version\":1,\"client_id\":\"11111111-2222-3333-4444-555555555555\",\"hostname\":\"PC-01\",\"version\":\"1.0.0.0\",\"uploader_enabled\":false}";

    // ---------- Announcement: parse ----------

    [Fact]
    public void Announcement_RoundTrip_ParsesOwnJson()
    {
        var original = new DiscoveryAnnouncement(1, Guid.NewGuid().ToString("D"), "DESKTOP-TEST", "1.0.0.0", true);
        Assert.True(DiscoveryAnnouncement.TryParse(Encoding.UTF8.GetBytes(original.ToJson()), out var parsed));
        Assert.Equal(original, parsed);
    }

    [Fact]
    public void Announcement_Parse_AcceptsSharedVector()
    {
        Assert.True(DiscoveryAnnouncement.TryParse(Encoding.UTF8.GetBytes(SharedValidJson), out var parsed));
        Assert.NotNull(parsed);
        Assert.Equal(1, parsed!.ProtocolVersion);
        Assert.Equal("11111111-2222-3333-4444-555555555555", parsed.ClientId);
        Assert.Equal("PC-01", parsed.Hostname);
        Assert.Equal("1.0.0.0", parsed.Version);
        Assert.False(parsed.UploaderEnabled);
    }

    [Theory]
    [InlineData("{\"protocol_version\":2,\"client_id\":\"11111111-2222-3333-4444-555555555555\",\"hostname\":\"PC\",\"version\":\"1.0.0.0\",\"uploader_enabled\":false}")]
    [InlineData("{\"protocol_version\":1,\"client_id\":\"bukan-guid\",\"hostname\":\"PC\",\"version\":\"1.0.0.0\",\"uploader_enabled\":false}")]
    [InlineData("{\"protocol_version\":1,\"client_id\":\"11111111-2222-3333-4444-555555555555\",\"hostname\":\"\",\"version\":\"1.0.0.0\",\"uploader_enabled\":false}")]
    [InlineData("{\"protocol_version\":1,\"client_id\":\"11111111-2222-3333-4444-555555555555\",\"hostname\":\"PC\",\"version\":\"1.0.0.0\"}")]
    [InlineData("{\"protocol_version\":1,\"client_id\":\"11111111-2222-3333-4444-555555555555\",\"hostname\":\"PC\",\"version\":\"1.0.0.0\",\"uploader_enabled\":\"ya\"}")]
    [InlineData("bukan json sama sekali")]
    [InlineData("")]
    public void Announcement_Parse_RejectsInvalid(string json)
    {
        Assert.False(DiscoveryAnnouncement.TryParse(Encoding.UTF8.GetBytes(json), out var parsed));
        Assert.Null(parsed);
    }

    [Fact]
    public void Announcement_Parse_RejectsOversized()
    {
        var big = new byte[DiscoveryAnnouncement.MaxDatagramBytes + 1];
        Assert.False(DiscoveryAnnouncement.TryParse(big, out _));
    }

    [Fact]
    public void Announcement_Parse_RejectsLongHostname()
    {
        var json = "{\"protocol_version\":1,\"client_id\":\"11111111-2222-3333-4444-555555555555\",\"hostname\":\""
            + new string('A', 65) + "\",\"version\":\"1.0.0.0\",\"uploader_enabled\":false}";
        Assert.False(DiscoveryAnnouncement.TryParse(Encoding.UTF8.GetBytes(json), out _));
    }

    // ---------- Broadcast targets ----------

    [Fact]
    public void BroadcastTargets_ComputesDirectedBroadcast()
    {
        var infos = new[]
        {
            new DiscoveryNetworkInfo("Wi-Fi", "Intel Wi-Fi", OperationalStatus.Up,
                IPAddress.Parse("10.0.0.108"), IPAddress.Parse("255.255.255.0")),
            new DiscoveryNetworkInfo("Ethernet", "Realtek", OperationalStatus.Up,
                IPAddress.Parse("10.0.5.20"), IPAddress.Parse("255.255.255.128")),
            new DiscoveryNetworkInfo("LAN", "Intel", OperationalStatus.Up,
                IPAddress.Parse("172.16.3.4"), IPAddress.Parse("255.255.0.0")),
        };

        var targets = DiscoveryAnnouncer.GetBroadcastTargets(infos, 5198);

        Assert.Equal(3, targets.Count);
        Assert.Contains(new IPEndPoint(IPAddress.Parse("10.0.0.255"), 5198), targets);
        Assert.Contains(new IPEndPoint(IPAddress.Parse("10.0.5.127"), 5198), targets);
        Assert.Contains(new IPEndPoint(IPAddress.Parse("172.16.255.255"), 5198), targets);
    }

    [Fact]
    public void BroadcastTargets_ExcludesLoopbackDownAndTailscale()
    {
        var infos = new[]
        {
            new DiscoveryNetworkInfo("Wi-Fi", "Intel Wi-Fi", OperationalStatus.Up,
                IPAddress.Parse("10.0.0.108"), IPAddress.Parse("255.255.255.0")),
            new DiscoveryNetworkInfo("Tailscale", "Tailscale Tunnel", OperationalStatus.Up,
                IPAddress.Parse("100.117.107.45"), IPAddress.Parse("255.255.255.255")),
            new DiscoveryNetworkInfo("Ethernet", "Realtek", OperationalStatus.Down,
                IPAddress.Parse("10.0.0.5"), IPAddress.Parse("255.255.255.0")),
            new DiscoveryNetworkInfo("Loopback Pseudo-Interface 1", "Software Loopback Interface 1", OperationalStatus.Up,
                IPAddress.Parse("127.0.0.1"), IPAddress.Parse("255.0.0.0")),
        };

        var targets = DiscoveryAnnouncer.GetBroadcastTargets(infos, 5198);

        Assert.Single(targets);
        Assert.Equal(new IPEndPoint(IPAddress.Parse("10.0.0.255"), 5198), targets[0]);
    }

    [Fact]
    public void BroadcastTargets_DeduplicatesSameSubnet()
    {
        var infos = new[]
        {
            new DiscoveryNetworkInfo("Wi-Fi", "Intel Wi-Fi", OperationalStatus.Up,
                IPAddress.Parse("10.0.0.108"), IPAddress.Parse("255.255.255.0")),
            new DiscoveryNetworkInfo("Wi-Fi 2", "Intel Wi-Fi", OperationalStatus.Up,
                IPAddress.Parse("10.0.0.200"), IPAddress.Parse("255.255.255.0")),
        };

        Assert.Single(DiscoveryAnnouncer.GetBroadcastTargets(infos, 5198));
    }

    // ---------- ClientIdentity ----------

    [Fact]
    public void ClientIdentity_GetOrCreate_IsStable()
    {
        var path = Path.Combine(NewTempDir(), "client.json");
        var store = new ClientIdentityStore(path);

        var first = store.GetOrCreate();
        var second = store.GetOrCreate();

        Assert.Equal(first, second);
        Assert.True(Guid.TryParse(first, out _));
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void ClientIdentity_Set_Overwrites()
    {
        var path = Path.Combine(NewTempDir(), "client.json");
        var store = new ClientIdentityStore(path);
        var id = Guid.NewGuid().ToString("D");

        store.Set(id);

        Assert.Equal(id, store.GetOrCreate());
    }

    [Fact]
    public void ClientIdentity_CorruptFile_Regenerates()
    {
        var path = Path.Combine(NewTempDir(), "client.json");
        File.WriteAllText(path, "ini bukan json {{{");
        var store = new ClientIdentityStore(path);

        var id = store.GetOrCreate();

        Assert.True(Guid.TryParse(id, out _));
        Assert.True(Guid.TryParse(new ClientIdentityStore(path).GetOrCreate(), out _));
    }

    [Fact]
    public void ClientIdentity_Set_RejectsNonGuid()
    {
        var store = new ClientIdentityStore(Path.Combine(NewTempDir(), "client.json"));
        Assert.Throws<ArgumentException>(() => store.Set("bukan-guid"));
    }

    // ---------- Announcer: UDP nyata ----------

    [Fact]
    public async Task Announcer_SendsDatagram_ToListener()
    {
        var dir = NewTempDir();
        var identity = new ClientIdentityStore(Path.Combine(dir, "client.json"));
        var announcer = new DiscoveryAnnouncer(identity, NullLogger<DiscoveryAnnouncer>.Instance);

        using var listener = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)listener.Client.LocalEndPoint!).Port;

        await announcer.AnnounceOnceAsync(
            new[] { new IPEndPoint(IPAddress.Loopback, port) },
            uploaderEnabled: true);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var received = await listener.ReceiveAsync(timeout.Token);
        Assert.True(DiscoveryAnnouncement.TryParse(received.Buffer, out var parsed));
        Assert.NotNull(parsed);
        Assert.Equal(identity.GetOrCreate(), parsed!.ClientId);
        Assert.Equal(Environment.MachineName, parsed.Hostname);
        Assert.True(parsed.UploaderEnabled);
    }

    // ---------- Worker ----------

    [Fact]
    public async Task DiscoveryWorker_Disabled_LogsAndReturns()
    {
        var logger = new CapturingLogger<DiscoveryWorker>();
        var worker = new DiscoveryWorker(
            Options.Create(new DiscoveryOptions { Enabled = false }),
            new DiscoveryAnnouncer(
                new ClientIdentityStore(Path.Combine(NewTempDir(), "client.json")),
                NullLogger<DiscoveryAnnouncer>.Instance),
            Options.Create(new UploaderOptions()),
            logger,
            platformCheck: () => true);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await worker.StartAsync(timeout.Token);

        // ExecuteAsync sudah selesai (pesan nonaktif tercatat); worker tidak jalan.
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!logger.Messages.Any(m => m.Contains("Discovery nonaktif")) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        Assert.Contains(logger.Messages, m => m.Contains("Discovery nonaktif"));
        await worker.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task DiscoveryWorker_Enabled_AnnouncesToProvidedTargets()
    {
        using var listener = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)listener.Client.LocalEndPoint!).Port;
        var logger = new CapturingLogger<DiscoveryWorker>();
        var worker = new DiscoveryWorker(
            Options.Create(new DiscoveryOptions { Enabled = true, Port = port, IntervalSeconds = 1 }),
            new DiscoveryAnnouncer(
                new ClientIdentityStore(Path.Combine(NewTempDir(), "client.json")),
                NullLogger<DiscoveryAnnouncer>.Instance),
            Options.Create(new UploaderOptions { Enabled = true, ClientId = "x", ServerBaseUrl = "http://127.0.0.1:5199" }),
            logger,
            _ => new[] { new IPEndPoint(IPAddress.Loopback, port) },
            platformCheck: () => true);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await worker.StartAsync(timeout.Token);

        var received = await listener.ReceiveAsync(timeout.Token);
        Assert.True(DiscoveryAnnouncement.TryParse(received.Buffer, out var parsed));
        Assert.NotNull(parsed);
        Assert.True(parsed!.UploaderEnabled);

        await worker.StopAsync(CancellationToken.None);
    }
}
