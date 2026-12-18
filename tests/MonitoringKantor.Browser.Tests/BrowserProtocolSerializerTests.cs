using System.Text;
using Xunit;

namespace MonitoringKantor.Browser.Tests;

public sealed class BrowserProtocolSerializerTests
{
    [Fact]
    public void Snapshot_RoundTrip_MempertahankanUrlLengkapDanUnicode()
    {
        var original = TestSnapshots.WithMeet();
        var bytes = BrowserProtocolSerializer.SerializeSnapshot(original);
        var restored = BrowserProtocolSerializer.DeserializeSnapshot(bytes);
        Assert.Equal(original.ActiveTab, restored.ActiveTab);
        Assert.Equal(original.MeetTabs[0], restored.MeetTabs[0]);
        Assert.Equal(bytes, BrowserProtocolSerializer.SerializeSnapshot(restored));
        Assert.Contains("\"protocol_version\":1", Encoding.UTF8.GetString(bytes));
        Assert.Contains("\"browser\":\"chrome\"", Encoding.UTF8.GetString(bytes));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{not-json")]
    [InlineData("null")]
    public void Deserialize_MenolakPayloadTidakValid(string payload) =>
        Assert.Throws<BrowserProtocolException>(() =>
            BrowserProtocolSerializer.DeserializeSnapshot(Encoding.UTF8.GetBytes(payload)));

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Validator_MenolakSequenceTidakPositif(long sequence) =>
        Assert.Throws<BrowserProtocolException>(() =>
            BrowserSnapshotValidator.ValidateAndThrow(TestSnapshots.Create(sequence: sequence)));

    [Fact]
    public void Validator_MenolakPengukuranMeetBasi() =>
        Assert.Throws<BrowserProtocolException>(() => BrowserSnapshotValidator.ValidateAndThrow(
            TestSnapshots.WithMeet() with
            {
                MeetTabs = [TestSnapshots.WithMeet().MeetTabs[0] with { MeasuredAt = TestSnapshots.SentAt.AddSeconds(-21) }]
            }));

    [Fact]
    public void Validator_MenolakMeetTanpaMediaAtauHostLain()
    {
        Assert.Throws<BrowserProtocolException>(() => BrowserSnapshotValidator.ValidateAndThrow(
            TestSnapshots.WithMeet() with
            {
                MeetTabs = [TestSnapshots.WithMeet().MeetTabs[0] with { AudioSending = false }]
            }));
        Assert.Throws<BrowserProtocolException>(() => BrowserSnapshotValidator.ValidateAndThrow(
            TestSnapshots.WithMeet() with
            {
                MeetTabs = [TestSnapshots.WithMeet().MeetTabs[0] with { Url = "https://evil.invalid/meet" }]
            }));
    }

    [Fact]
    public void SnapshotTanpaTab_TetapMenyertakanActiveTabNull()
    {
        var bytes = BrowserProtocolSerializer.SerializeSnapshot(TestSnapshots.Create() with { ActiveTab = null });
        Assert.Contains("\"active_tab\":null", Encoding.UTF8.GetString(bytes));
        Assert.Null(BrowserProtocolSerializer.DeserializeSnapshot(bytes).ActiveTab);
    }

    [Fact]
    public void Deserialize_MenolakFieldWajibYangHilang()
    {
        var payload = """
            {"protocol_version":1,"type":"browser_snapshot","session_id":"session-01","sequence":1,
             "sent_at":"2026-12-19T10:15:30+00:00","active_tab":null,"meet_tabs":[]}
            """;
        Assert.Throws<BrowserProtocolException>(() => BrowserProtocolSerializer.DeserializeSnapshot(Encoding.UTF8.GetBytes(payload)));
    }

    [Fact]
    public void Ack_SerialisasiMemakaiSnakeCase()
    {
        var json = Encoding.UTF8.GetString(BrowserProtocolSerializer.SerializeAck(
            new BrowserAck { SessionId = "session-01", Sequence = 2, Accepted = true }));
        Assert.Contains("\"session_id\":\"session-01\"", json);
        Assert.Contains("\"accepted\":true", json);
    }
}
