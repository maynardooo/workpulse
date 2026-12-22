using System.IO;
using System.Text;
using System.Text.Json;
using AgentMessage = MonitoringKantor.Agent.Ipc.ServicePipeProtocol.AgentMessage;
using MonitoringKantor.Agent.Ipc;
using MonitoringKantor.Core.Domain;
using Xunit;
using System.Runtime.Versioning;


namespace MonitoringKantor.Agent.Tests;

public sealed class ServicePipeProtocolTests
{
    [Fact]
    public void SerializeRequest_ObservationMessage_MenggunakanSnakeCase()
    {
        var observation = new AgentObservation
        {
            Timestamp = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.FromHours(7)),
            App = "notepad.exe",
            IdleFor = TimeSpan.FromMinutes(5),
            WindowTitle = "Untitled - Notepad"
        };

        var message = new AgentMessage
        {
            ProtocolVersion = 1,
            Type = "observation",
            SessionId = "1",
            Observation = observation,
            MonotonicSequence = 42,
            SentAt = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.FromHours(7))
        };

        var payload = ServicePipeProtocol.SerializeRequest(message);
        var json = Encoding.UTF8.GetString(payload);

        // Verifikasi naming policy snake_case
        Assert.Contains("\"protocol_version\":1", json);
        Assert.Contains("\"type\":\"observation\"", json);
        Assert.Contains("\"session_id\":\"1\"", json);
        Assert.Contains("\"monotonic_sequence\":42", json);
        Assert.Contains("\"sent_at\"", json);
        Assert.Contains("\"app\":\"notepad.exe\"", json);
        Assert.Contains("\"idle_for\"", json);
        Assert.Contains("\"window_title\":\"Untitled - Notepad\"", json);
    }

    [Fact]
    public void SerializeRequest_Null_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => ServicePipeProtocol.SerializeRequest(null!));
    }

    [Fact]
    public void DeserializeResponse_ValidAck_ReturnsResponse()
    {
        var json = """{"protocol_version":1,"type":"ack","session_id":"1","accepted":true}""";
        var payload = Encoding.UTF8.GetBytes(json);

        var response = ServicePipeProtocol.DeserializeResponse(payload);

        Assert.Equal(1, response.ProtocolVersion);
        Assert.Equal("ack", response.Type);
        Assert.Equal("1", response.SessionId);
        Assert.True(response.Accepted);
        Assert.Null(response.ErrorCode);
        Assert.Null(response.ErrorMessage);
    }

    [Fact]
    public void DeserializeResponse_ValidError_ReturnsResponse()
    {
        var json = """{"protocol_version":1,"type":"error","session_id":"1","accepted":false,"error_code":"invalid_sequence","error_message":"monotonic_sequence duplikat."}""";
        var payload = Encoding.UTF8.GetBytes(json);

        var response = ServicePipeProtocol.DeserializeResponse(payload);

        Assert.False(response.Accepted);
        Assert.Equal("invalid_sequence", response.ErrorCode);
        Assert.Equal("monotonic_sequence duplikat.", response.ErrorMessage);
    }

    [Fact]
    public void DeserializeResponse_EmptyPayload_ThrowsArgumentException()
    {
        Assert.Throws<ArgumentException>(() => ServicePipeProtocol.DeserializeResponse(ReadOnlySpan<byte>.Empty));
    }

    [Fact]
    public void DeserializeResponse_InvalidJson_ThrowsArgumentException()
    {
        Assert.Throws<ArgumentException>(() =>
            ServicePipeProtocol.DeserializeResponse(Encoding.UTF8.GetBytes("not json at all")));
    }

    [Fact]
    public async Task LengthPrefixedFraming_RoundTrip_WithProtocolPayload()
    {
        var message = new AgentMessage
        {
            ProtocolVersion = 1,
            Type = "hello",
            SessionId = "1",
            MonotonicSequence = null,
            SentAt = DateTimeOffset.UtcNow
        };
        var payload = ServicePipeProtocol.SerializeRequest(message);

        using var stream = new MemoryStream();
        await MonitoringKantor.Browser.LengthPrefixedFraming.WriteAsync(stream, payload);
        stream.Position = 0;

        var restored = await MonitoringKantor.Browser.LengthPrefixedFraming.ReadAsync(stream);
        Assert.NotNull(restored);
        Assert.Equal(payload.ToArray(), restored.Value.ToArray());
    }
}

public sealed class ServicePipeClientTests
{
    [Fact]
    public void Constructor_NonWindows_ThrowsPlatformNotSupportedException()
    {
        if (OperatingSystem.IsWindows()) return;
        // ServicePipeClient khusus Windows; test ini hanya jalan di Windows.
#pragma warning disable CA1416
        Assert.Throws<PlatformNotSupportedException>(() => new ServicePipeClient());
#pragma warning restore CA1416
    }

    [Fact]
    public void Constructor_Windows_ReturnsInstance()
    {
        if (!OperatingSystem.IsWindows()) return;
        var client = new ServicePipeClient();
        Assert.False(client.IsConnected);
    }
}