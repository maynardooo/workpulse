using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using WorkPulse.Server.Models;
using Xunit;

namespace WorkPulse.Server.Tests;

/// <summary>
/// Regresi bug trial bersih rc1 (2026-12-31):
/// 1. PC pairing tampil "PC belum bernama" — nama pairing harus jadi
///    nama tampil awal.
/// 2. Kartu Jam PC semua "Belum diketahui" — /clients/agents (sumber
///    kartu) tidak membawa field clock_*; ambang default 60 detik.
/// </summary>
public class TrialBersihBugTests : IClassFixture<TestFixture>
{
    private readonly TestFixture _fixture;

    public TrialBersihBugTests(TestFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task PairingVerify_NamaPairingJadiNamaTampil()
    {
        var issued = await _fixture.HttpClient.PostAsJsonAsync(
            "/admin/pairing/issue", new { pc_name = "PC-TRIAL" });
        Assert.Equal(HttpStatusCode.Created, issued.StatusCode);
        string code;
        using (var doc = JsonDocument.Parse(await issued.Content.ReadAsStringAsync()))
            code = doc.RootElement.GetProperty("code").GetString()!;

        var verified = await _fixture.AnonymousHttpClient.PostAsJsonAsync(
            "/pairing/verify", new { pc_name = "PC-TRIAL", code });
        Assert.Equal(HttpStatusCode.OK, verified.StatusCode);
        string clientId;
        using (var doc = JsonDocument.Parse(await verified.Content.ReadAsStringAsync()))
            clientId = doc.RootElement.GetProperty("client_id").GetString()!;

        Assert.Equal("PC-TRIAL", _fixture.SqliteStorage.GetDisplayName(clientId));
    }

    [Fact]
    public async Task Agents_MembawaFieldClockDanAmbang60()
    {
        _fixture.SqliteStorage.SetAgentVersion(
            _fixture.TestClientId, "1.0.0", DateTimeOffset.UtcNow);
        _fixture.SqliteStorage.SetClockOffset(new ClockOffset
        {
            ClientId = _fixture.TestClientId,
            OffsetSeconds = 5,
            ClientTime = DateTimeOffset.UtcNow,
            ServerTime = DateTimeOffset.UtcNow.AddSeconds(-5),
            ThresholdSeconds = 60,
            ExceedsThreshold = false,
            SyncStatus = "synced",
            UpdatedAt = DateTimeOffset.UtcNow,
        });

        var resp = await _fixture.HttpClient.GetAsync("/clients/agents");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var row = doc.RootElement.EnumerateArray()
            .Single(r => r.GetProperty("client_id").GetString() == _fixture.TestClientId);

        Assert.Equal(5, row.GetProperty("clock_offset_seconds").GetDouble());
        Assert.Equal(60, row.GetProperty("clock_threshold_seconds").GetInt32());
        Assert.False(row.GetProperty("clock_exceeds_threshold").GetBoolean());
        Assert.Equal("synced", row.GetProperty("clock_sync_status").GetString());
        Assert.False(string.IsNullOrEmpty(
            row.GetProperty("clock_last_client_time").GetString()));
        Assert.False(string.IsNullOrEmpty(
            row.GetProperty("clock_server_time").GetString()));
    }
}
