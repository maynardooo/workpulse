using System.Net;
using System.Text;
using System.Text.Json;
using WorkPulse.Server.Models;
using WorkPulse.Server.Services;
using Xunit;

namespace WorkPulse.Server.Tests;

/// <summary>
/// Tes indikator kesehatan PC (item 2): status per client dari 3 sinyal yang
/// sudah ada (live, upload, discovery).
///
/// Tes unit murni + deterministik: `now` di-inject, tanpa Thread.Sleep dan
/// tanpa bergantung pada urutan eksekusi — jadi tidak flaky.
/// Tes HTTP membuktikan ujung-ke-ujungnya lewat /clients dan
/// /clients/discovered, termasuk bahwa DI benar-benar menyuntik LiveStateStore
/// ke ReadEndpoints (alasan "Live ..." hanya mungkin bila live terlihat).
/// </summary>
public class ClientHealthTests : IClassFixture<TestFixture>
{
    private readonly TestFixture _fixture;

    public ClientHealthTests(TestFixture fixture)
    {
        _fixture = fixture;
    }

    // Ambang berasal dari satu tempat (ClientHealthThresholds) — tes memakai
    // konstanta itu, bukan angka salinan, supaya perubahan ambang yang sah
    // tidak mematahkan tes karena angka berbeda.
    private static readonly DateTimeOffset Now = new(2026, 12, 25, 6, 0, 0, TimeSpan.Zero);

    private static ClientHealthSignals Signals(
        int? liveSecondsAgo, int? uploadSecondsAgo, int? discoverySecondsAgo, bool enrolled = true)
        => new(
            liveSecondsAgo.HasValue ? Now.AddSeconds(-liveSecondsAgo.Value) : null,
            uploadSecondsAgo.HasValue ? Now.AddSeconds(-uploadSecondsAgo.Value) : null,
            discoverySecondsAgo.HasValue ? Now.AddSeconds(-discoverySecondsAgo.Value) : null,
            enrolled);

    [Fact]
    public void Online_AllFresh()
    {
        var health = ClientHealthEvaluator.Evaluate(Signals(2, 30, 30), Now);
        Assert.Equal(ClientHealthEvaluator.Online, health.Status);
        Assert.Equal("Live 2 dtk lalu", health.StatusReason);
    }

    [Fact]
    public void Online_UploadFresh_LiveStale()
    {
        // Agent masih mengunggah interval, hanya kanal live-nya yang diam.
        var health = ClientHealthEvaluator.Evaluate(Signals(300, 45, 300), Now);
        Assert.Equal(ClientHealthEvaluator.Online, health.Status);
        Assert.Equal("Upload 45 dtk lalu · live terakhir 5 mnt lalu", health.StatusReason);
    }

    [Fact]
    public void Online_UploadFresh_NoLiveEver()
    {
        var health = ClientHealthEvaluator.Evaluate(Signals(null, 30, 300), Now);
        Assert.Equal(ClientHealthEvaluator.Online, health.Status);
        Assert.Equal("Upload 30 dtk lalu · belum ada live", health.StatusReason);
    }

    [Fact]
    public void AgentIssue_DiscoveryFresh_LiveAndUploadStale()
    {
        var health = ClientHealthEvaluator.Evaluate(Signals(300, 300, 30), Now);
        Assert.Equal(ClientHealthEvaluator.AgentIssue, health.Status);
        Assert.Equal("PC terlihat di LAN 30 dtk lalu tapi tidak ada live/upload selama 5 mnt", health.StatusReason);
    }

    [Fact]
    public void AgentIssue_NoLiveOrUploadEver()
    {
        var health = ClientHealthEvaluator.Evaluate(Signals(null, null, 20), Now);
        Assert.Equal(ClientHealthEvaluator.AgentIssue, health.Status);
        Assert.Equal("PC terlihat di LAN 20 dtk lalu tapi tidak ada live/upload sama sekali", health.StatusReason);
    }

    [Fact]
    public void PcOff_AllStale()
    {
        var health = ClientHealthEvaluator.Evaluate(Signals(3600, 3600, 3600), Now);
        Assert.Equal(ClientHealthEvaluator.PcOff, health.Status);
        Assert.Equal("Tidak ada live/upload/discovery — terakhir terlihat 1 jam 0 mnt lalu", health.StatusReason);
    }

    [Fact]
    public void PcOff_AllNull()
    {
        var health = ClientHealthEvaluator.Evaluate(Signals(null, null, null), Now);
        Assert.Equal(ClientHealthEvaluator.PcOff, health.Status);
        Assert.Equal("Belum pernah terlihat — tidak ada live/upload/discovery", health.StatusReason);
    }

    [Fact]
    public void NotEnrolled_DiscoveryFresh()
    {
        var health = ClientHealthEvaluator.Evaluate(Signals(null, null, 30, enrolled: false), Now);
        Assert.Equal(ClientHealthEvaluator.NotEnrolled, health.Status);
        Assert.Equal("Belum terdaftar — terakhir terlihat di LAN 30 dtk lalu", health.StatusReason);
    }

    [Fact]
    public void NotEnrolled_NoDiscovery()
    {
        var health = ClientHealthEvaluator.Evaluate(Signals(null, null, null, enrolled: false), Now);
        Assert.Equal(ClientHealthEvaluator.NotEnrolled, health.Status);
        Assert.Equal("Belum terdaftar — belum pernah terlihat di LAN", health.StatusReason);
    }

    [Fact]
    public void Boundary_LiveExactlyAtThreshold_IsOnline()
    {
        var at = ClientHealthEvaluator.Evaluate(Signals(ClientHealthThresholds.LiveStaleSeconds, 3600, 3600), Now);
        Assert.Equal(ClientHealthEvaluator.Online, at.Status);

        var past = ClientHealthEvaluator.Evaluate(Signals(ClientHealthThresholds.LiveStaleSeconds + 1, 3600, 3600), Now);
        Assert.Equal(ClientHealthEvaluator.PcOff, past.Status);
    }

    [Fact]
    public void Boundary_UploadAndDiscoveryThresholds()
    {
        // Upload tepat 180 dtk masih segar → Online.
        var uploadAt = ClientHealthEvaluator.Evaluate(Signals(3600, ClientHealthThresholds.UploadStaleSeconds, 3600), Now);
        Assert.Equal(ClientHealthEvaluator.Online, uploadAt.Status);

        // Upload 181 dtk + discovery tepat 180 dtk → Agent bermasalah.
        var discAt = ClientHealthEvaluator.Evaluate(
            Signals(3600, ClientHealthThresholds.UploadStaleSeconds + 1, ClientHealthThresholds.DiscoveryStaleSeconds), Now);
        Assert.Equal(ClientHealthEvaluator.AgentIssue, discAt.Status);

        // Discovery 181 dtk juga → PC mati/tidur.
        var discPast = ClientHealthEvaluator.Evaluate(
            Signals(3600, 3600, ClientHealthThresholds.DiscoveryStaleSeconds + 1), Now);
        Assert.Equal(ClientHealthEvaluator.PcOff, discPast.Status);
    }

    // ---------- tes HTTP (ujung ke ujung) ----------

    private static async Task<JsonElement> GetClientsRowAsync(HttpClient http, string clientId)
    {
        var response = await http.GetAsync("/clients");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        foreach (var row in doc.RootElement.EnumerateArray())
        {
            if (row.GetProperty("client_id").GetString() == clientId)
            {
                return row.Clone();
            }
        }
        throw new Xunit.Sdk.XunitException($"client '{clientId}' tidak ada di /clients: {doc.RootElement}");
    }

    private static async Task IngestTodayAsync(TestFixture fixture)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd");
        var body = $$"""
            {"protocol_version":1,"lines":[{"start":"{{today}}T04:18:25.0000000+07:00","end":"{{today}}T04:18:36.7030000+07:00","dur":11,"state":"active_app","app":"chrome.exe","title":"Health"}]}
            """;
        var resp = await fixture.HttpClient.PostAsync($"/ingest/{fixture.TestClientId}/activity/{today}",
            new StringContent(body, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }

    [Fact]
    public async Task Clients_AfterIngest_IsOnline_WithLegacyFields()
    {
        await IngestTodayAsync(_fixture);
        var row = await GetClientsRowAsync(_fixture.HttpClient, _fixture.TestClientId);
        // Field lama tetap ada apa adanya.
        Assert.True(row.TryGetProperty("last_seen", out _));
        Assert.False(string.IsNullOrWhiteSpace(row.GetProperty("last_seen").GetString()));
        // Field baru.
        Assert.Equal(ClientHealthEvaluator.Online, row.GetProperty("status").GetString());
        Assert.False(string.IsNullOrWhiteSpace(row.GetProperty("status_reason").GetString()));
    }

    [Fact]
    public async Task Clients_AfterLivePost_ReasonSaysLive()
    {
        // POST /live saja tidak pernah membuat baris client — /clients hanya
        // mengiterasi client_last_seen (diisi ingest). Ingest satu batch dulu
        // di sini supaya tes tidak bergantung pada urutan tes saudaranya.
        await IngestTodayAsync(_fixture);
        // Membuktikan DI menyuntik LiveStateStore ke ReadEndpoints: alasan
        // "Live ..." hanya mungkin bila live state benar-benar terlihat di
        // endpoint baca (tanpa wiring, alasannya akan berbunyi "Upload ...").
        var body = "{\"state\":2,\"app\":\"chrome.exe\",\"title\":\"T\",\"since\":\"2026-12-25T11:18:04+07:00\"}";
        var post = await _fixture.HttpClient.PostAsync($"/live/{_fixture.TestClientId}",
            new StringContent(body, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, post.StatusCode);

        var row = await GetClientsRowAsync(_fixture.HttpClient, _fixture.TestClientId);
        Assert.Equal(ClientHealthEvaluator.Online, row.GetProperty("status").GetString());
        Assert.StartsWith("Live ", row.GetProperty("status_reason").GetString());
    }

    [Fact]
    public async Task Discovered_Unenrolled_IsNotEnrolled()
    {
        const string clientId = "health-test-unenrolled";
        _fixture.SqliteStorage.UpsertDiscovered(clientId, "PC-BELUM-ENROLL", "10.0.0.99", "1.0.0.0");

        var response = await _fixture.HttpClient.GetAsync("/clients/discovered");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        JsonElement? found = null;
        foreach (var row in doc.RootElement.EnumerateArray())
        {
            if (row.GetProperty("client_id").GetString() == clientId)
            {
                found = row.Clone();
            }
        }
        Assert.True(found.HasValue, $"client '{clientId}' tidak ada di /clients/discovered");
        Assert.False(found!.Value.GetProperty("enrolled").GetBoolean());
        Assert.Equal(ClientHealthEvaluator.NotEnrolled, found.Value.GetProperty("status").GetString());
        Assert.Contains("Belum terdaftar", found.Value.GetProperty("status_reason").GetString());
    }

    [Fact]
    public async Task Discovered_EnrolledFreshUpload_IsOnline()
    {
        await IngestTodayAsync(_fixture);
        _fixture.SqliteStorage.UpsertDiscovered(_fixture.TestClientId, "PC-TEST", "10.0.0.100", "1.0.0.0");

        var response = await _fixture.HttpClient.GetAsync("/clients/discovered");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        JsonElement? found = null;
        foreach (var row in doc.RootElement.EnumerateArray())
        {
            if (row.GetProperty("client_id").GetString() == _fixture.TestClientId)
            {
                found = row.Clone();
            }
        }
        Assert.True(found.HasValue, "test client tidak ada di /clients/discovered");
        Assert.True(found!.Value.GetProperty("enrolled").GetBoolean());
        Assert.Equal(ClientHealthEvaluator.Online, found.Value.GetProperty("status").GetString());
    }
}
