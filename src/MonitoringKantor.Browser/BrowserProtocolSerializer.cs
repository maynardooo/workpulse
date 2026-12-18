using System.Text.Json;
using System.Text.Json.Serialization;

namespace MonitoringKantor.Browser;

public static class BrowserProtocolSerializer
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) }
    };

    public static byte[] SerializeSnapshot(BrowserSnapshot snapshot)
    {
        BrowserSnapshotValidator.ValidateAndThrow(snapshot);
        return JsonSerializer.SerializeToUtf8Bytes(snapshot, Options);
    }

    public static BrowserSnapshot DeserializeSnapshot(ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty) throw new BrowserProtocolException("invalid_message", "Payload browser kosong.");
        try
        {
            var snapshot = JsonSerializer.Deserialize<BrowserSnapshot>(payload, Options);
            if (snapshot is null) throw new BrowserProtocolException("invalid_message", "Payload browser berisi null.");
            BrowserSnapshotValidator.ValidateAndThrow(snapshot);
            return snapshot;
        }
        catch (JsonException ex)
        {
            throw new BrowserProtocolException("invalid_message", "JSON snapshot browser tidak valid.", ex);
        }
    }

    public static byte[] SerializeAck(BrowserAck ack) => JsonSerializer.SerializeToUtf8Bytes(ack, Options);
}

public static class BrowserSnapshotValidator
{
    public static void ValidateAndThrow(BrowserSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.ProtocolVersion != BrowserProtocol.Version || snapshot.Type != BrowserProtocol.MessageType)
            throw new BrowserProtocolException("invalid_message", "Versi atau tipe pesan browser tidak didukung.");
        if (string.IsNullOrWhiteSpace(snapshot.SessionId) || snapshot.SessionId.Length > 64 ||
            !snapshot.SessionId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new BrowserProtocolException("invalid_message", "session_id harus 1-64 karakter alfanumerik/strip/underscore.");
        if (snapshot.Sequence <= 0) throw new BrowserProtocolException("invalid_message", "sequence harus positif.");
        if (!Enum.IsDefined(snapshot.Browser)) throw new BrowserProtocolException("invalid_message", "Nama browser tidak dikenal.");
        if (snapshot.SentAt == default) throw new BrowserProtocolException("invalid_message", "sent_at wajib diisi.");
        if (snapshot.ActiveTab is not null) ValidateActiveTab(snapshot.ActiveTab);
        if (snapshot.MeetTabs is null) throw new BrowserProtocolException("invalid_message", "meet_tabs wajib berupa array.");
        if (snapshot.MeetTabs.Count > 1024) throw new BrowserProtocolException("invalid_message", "Terlalu banyak tab Meet dalam snapshot.");
        var ids = new HashSet<long>();
        foreach (var meet in snapshot.MeetTabs)
        {
            if (meet is null) throw new BrowserProtocolException("invalid_message", "Entri meet_tabs tidak boleh null.");
            if (meet.TabId <= 0 || !ids.Add(meet.TabId))
                throw new BrowserProtocolException("invalid_message", "tab_id Meet harus positif dan unik.");
            ValidateUrl(meet.Url, requireMeet: true);
            if (!meet.AudioSending && !meet.VideoSending)
                throw new BrowserProtocolException("invalid_message", "Tab Meet harus mengirim audio dan/atau video.");
            if (meet.MeasuredAt == default) throw new BrowserProtocolException("invalid_message", "measured_at wajib diisi.");
            var age = snapshot.SentAt - meet.MeasuredAt;
            if (age > BrowserProtocol.MeetMeasurementLifetime || age < -TimeSpan.FromSeconds(5))
                throw new BrowserProtocolException("invalid_message", "Pengukuran Meet basi atau berada terlalu jauh di masa depan.");
        }
    }

    private static void ValidateActiveTab(BrowserTabSnapshot tab)
    {
        if (tab.TabId <= 0 || tab.WindowId <= 0)
            throw new BrowserProtocolException("invalid_message", "tab_id/window_id harus positif.");
        ValidateUrl(tab.Url, requireMeet: false);
        if (tab.Title is null) throw new BrowserProtocolException("invalid_message", "Judul tab tidak boleh null.");
    }

    private static void ValidateUrl(string url, bool requireMeet)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            throw new BrowserProtocolException("invalid_message", "URL tab harus berupa URI absolut.");
        if (requireMeet && (uri.Scheme != Uri.UriSchemeHttps ||
            !uri.Host.Equals("meet.google.com", StringComparison.OrdinalIgnoreCase)))
            throw new BrowserProtocolException("invalid_message", "URL sinyal rapat harus HTTPS meet.google.com.");
    }
}
