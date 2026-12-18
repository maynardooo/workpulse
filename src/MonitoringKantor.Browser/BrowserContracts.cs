using System.Text.Json.Serialization;

namespace MonitoringKantor.Browser;

public enum BrowserKind { Chrome, Edge, Firefox }

public sealed record BrowserTabSnapshot
{
    public required long TabId { get; init; }
    public required long WindowId { get; init; }
    public required string Url { get; init; }
    public required string Title { get; init; }
}

public sealed record MeetTabSnapshot
{
    public required long TabId { get; init; }
    public required string Url { get; init; }
    [JsonRequired] public bool AudioSending { get; init; }
    [JsonRequired] public bool VideoSending { get; init; }
    [JsonRequired] public DateTimeOffset MeasuredAt { get; init; }
}

public sealed record BrowserSnapshot
{
    [JsonRequired] public int ProtocolVersion { get; init; } = 1;
    [JsonRequired] public string Type { get; init; } = BrowserProtocol.MessageType;
    public required string SessionId { get; init; }
    public required long Sequence { get; init; }
    [JsonRequired] public BrowserKind Browser { get; init; }
    [JsonRequired] public DateTimeOffset SentAt { get; init; }
    [JsonRequired] public BrowserTabSnapshot? ActiveTab { get; init; }
    [JsonRequired] public IReadOnlyList<MeetTabSnapshot> MeetTabs { get; init; } = [];
}

public sealed record BrowserAck
{
    public int ProtocolVersion { get; init; } = 1;
    public string Type { get; init; } = "ack";
    public required string SessionId { get; init; }
    public required long Sequence { get; init; }
    public bool Accepted { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ErrorCode { get; init; }
}

public static class BrowserProtocol
{
    public const int Version = 1;
    public const int MaxMessageBytes = 1024 * 1024;
    public const string MessageType = "browser_snapshot";
    public static readonly TimeSpan SnapshotLifetime = TimeSpan.FromSeconds(45);
    public static readonly TimeSpan MeetMeasurementLifetime = TimeSpan.FromSeconds(20);
}

public sealed class BrowserProtocolException(string code, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public string Code { get; } = code;
}
