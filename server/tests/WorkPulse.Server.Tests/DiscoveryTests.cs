using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using WorkPulse.Server.Services;
using WorkPulse.Server.Storage;
using Xunit;

namespace WorkPulse.Server.Tests;

public sealed class DiscoveryTests : IClassFixture<TestFixture>, IDisposable
{
    private readonly TestFixture _fixture;
    private readonly List<string> _tempDirs = new();
    private readonly List<DiscoveryListener> _listeners = new();

    public DiscoveryTests(TestFixture fixture)
    {
        _fixture = fixture;
    }

    public void Dispose()
    {
        foreach (var listener in _listeners)
        {
            try
            {
                listener.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
            }
            catch
            {
            }
        }

        foreach (var dir in _tempDirs)
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch
            {
            }
        }
    }

    // Vektor uji yang SAMA dengan tes client (DiscoveryTests di WorkPulse.Service.Tests).
    // Format datagram dijaga tetap sama di kedua sisi; ubah keduanya.
    private const string SharedValidJson =
        "{\"protocol_version\":1,\"client_id\":\"11111111-2222-3333-4444-555555555555\",\"hostname\":\"PC-01\",\"version\":\"1.0.0.0\",\"uploader_enabled\":false}";

    private string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wps-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private static SqliteStorage NewStorage(string dir) =>
        new(Path.Combine(dir, "workpulse.db"));

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, int timeoutMs = 3000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(50);
        }

        return condition();
    }

    // ---------- Announcement: parse ----------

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
    [InlineData("bukan json sama sekali")]
    [InlineData("")]
    public void Announcement_Parse_RejectsInvalid(string json)
    {
        Assert.False(DiscoveryAnnouncement.TryParse(Encoding.UTF8.GetBytes(json), out var parsed));
        Assert.Null(parsed);
    }

    // ---------- Listener: UDP nyata ----------

    [Fact]
    public async Task Listener_ValidDatagram_CreatesDiscoveredRow()
    {
        var storage = NewStorage(NewTempDir());
        var listener = new DiscoveryListener(
            storage, NullLogger<DiscoveryListener>.Instance, new DiscoveryOptions(0, true));
        _listeners.Add(listener);
        await listener.StartAsync(CancellationToken.None);

        Assert.True(await WaitUntilAsync(() => listener.BoundPort != 0));
        var port = listener.BoundPort;

        using var sender = new UdpClient();
        var bytes = Encoding.UTF8.GetBytes(SharedValidJson);
        await sender.SendAsync(bytes, bytes.Length, new IPEndPoint(IPAddress.Loopback, port));

        Assert.True(await WaitUntilAsync(() => storage.GetDiscoveredClients().Count == 1));
        var row = storage.GetDiscoveredClients()[0];
        Assert.Equal("11111111-2222-3333-4444-555555555555", row.ClientId);
        Assert.Equal("PC-01", row.Hostname);
        Assert.Equal("127.0.0.1", row.LanIp);
        Assert.Equal("1.0.0.0", row.Version);
        Assert.False(string.IsNullOrWhiteSpace(row.FirstSeen));
        Assert.False(string.IsNullOrWhiteSpace(row.LastSeen));
    }

    [Fact]
    public async Task Listener_InvalidDatagram_Ignored()
    {
        var storage = NewStorage(NewTempDir());
        var listener = new DiscoveryListener(
            storage, NullLogger<DiscoveryListener>.Instance, new DiscoveryOptions(0, true));
        _listeners.Add(listener);
        await listener.StartAsync(CancellationToken.None);

        Assert.True(await WaitUntilAsync(() => listener.BoundPort != 0));

        using var sender = new UdpClient();
        var bytes = Encoding.UTF8.GetBytes("bukan pengumuman workpulse");
        await sender.SendAsync(bytes, bytes.Length, new IPEndPoint(IPAddress.Loopback, listener.BoundPort));

        await Task.Delay(500);
        Assert.Empty(storage.GetDiscoveredClients());
    }

    [Fact]
    public async Task Listener_SecondAnnouncement_UpdatesLastSeen_KeepsOneRow()
    {
        var storage = NewStorage(NewTempDir());
        var listener = new DiscoveryListener(
            storage, NullLogger<DiscoveryListener>.Instance, new DiscoveryOptions(0, true));
        _listeners.Add(listener);
        await listener.StartAsync(CancellationToken.None);

        Assert.True(await WaitUntilAsync(() => listener.BoundPort != 0));
        var port = listener.BoundPort;

        using var sender = new UdpClient();
        var bytes = Encoding.UTF8.GetBytes(SharedValidJson);
        await sender.SendAsync(bytes, bytes.Length, new IPEndPoint(IPAddress.Loopback, port));
        Assert.True(await WaitUntilAsync(() => storage.GetDiscoveredClients().Count == 1));
        var firstSeen = storage.GetDiscoveredClients()[0].LastSeen;

        await Task.Delay(1100);
        await sender.SendAsync(bytes, bytes.Length, new IPEndPoint(IPAddress.Loopback, port));
        Assert.True(await WaitUntilAsync(() =>
        {
            var rows = storage.GetDiscoveredClients();
            return rows.Count == 1 && rows[0].LastSeen != firstSeen;
        }));

        var row = storage.GetDiscoveredClients()[0];
        Assert.Equal(row.FirstSeen, storage.GetDiscoveredClients()[0].FirstSeen);
    }

    [Fact]
    public async Task Listener_BindConflict_DoesNotThrow()
    {
        var storage = NewStorage(NewTempDir());
        var first = new DiscoveryListener(
            storage, NullLogger<DiscoveryListener>.Instance, new DiscoveryOptions(0, true));
        _listeners.Add(first);
        await first.StartAsync(CancellationToken.None);
        Assert.True(await WaitUntilAsync(() => first.BoundPort != 0));

        // Listener kedua di port yang sama: StartAsync harus kembali normal
        // (listener mencatat Warning dan nonaktif, bukan meledak).
        var second = new DiscoveryListener(
            storage, NullLogger<DiscoveryListener>.Instance, new DiscoveryOptions(first.BoundPort, true));
        _listeners.Add(second);
        await second.StartAsync(CancellationToken.None);
        await Task.Delay(300);
        Assert.Equal(0, second.BoundPort);
    }

    [Fact]
    public async Task Listener_Disabled_DoesNotBind()
    {
        var storage = NewStorage(NewTempDir());
        var listener = new DiscoveryListener(
            storage, NullLogger<DiscoveryListener>.Instance, new DiscoveryOptions(0, false));
        _listeners.Add(listener);
        await listener.StartAsync(CancellationToken.None);
        await Task.Delay(300);
        Assert.Equal(0, listener.BoundPort);
    }

    // ---------- Endpoint ----------

    [Fact]
    public async Task DiscoveredEndpoint_ReturnsSeededRows_WithEnrolledFlag()
    {
        _fixture.SqliteStorage.UpsertDiscovered(
            _fixture.TestClientId, "DESKTOP-TEST", "10.0.0.108", "1.0.0.0");
        _fixture.SqliteStorage.UpsertDiscovered(
            "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee", "DESKTOP-BARU", "10.0.0.109", "1.0.0.0");

        var response = await _fixture.HttpClient.GetAsync("/clients/discovered");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        var rows = doc.RootElement.EnumerateArray().ToList();
        Assert.Equal(2, rows.Count);

        var enrolled = rows.First(r => r.GetProperty("client_id").GetString() == _fixture.TestClientId);
        Assert.True(enrolled.GetProperty("enrolled").GetBoolean());
        Assert.Equal("DESKTOP-TEST", enrolled.GetProperty("hostname").GetString());
        Assert.Equal("10.0.0.108", enrolled.GetProperty("lan_ip").GetString());

        var unknown = rows.First(r => r.GetProperty("client_id").GetString() == "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        Assert.False(unknown.GetProperty("enrolled").GetBoolean());
    }
}
