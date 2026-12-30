using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using WorkPulse.Server.Endpoints;
using WorkPulse.Server.Models;
using Xunit;

namespace WorkPulse.Server.Tests;

/// <summary>
/// Tes hapus koneksi PC — POST /admin/clients/delete.
/// Nama pembanding = nama yang tampil di Daftar PC (alias bila ada, bila
/// tidak hostname discovery non-sintetis, bila tidak ada "PC belum bernama"
/// — sama dengan aturan frontend category.js displayNameOf).
/// Tiap tes memakai client_id sendiri supaya tidak saling mengotori (satu
/// fixture/DB dipakai bersama dalam satu class).
/// </summary>
public class DeleteClientTests : IClassFixture<TestFixture>
{
    private readonly TestFixture _fixture;

    public DeleteClientTests(TestFixture fixture)
    {
        _fixture = fixture;
    }

    private void SeedDiscovered(string clientId, string hostname)
    {
        _fixture.SqliteStorage.UpsertDiscovered(clientId, hostname, "10.0.0.50", "1.0.0.0");
    }

    private void SeedClient(string clientId, string? hostname, string? displayName)
    {
        if (hostname is not null)
        {
            SeedDiscovered(clientId, hostname);
        }

        if (displayName is not null)
        {
            _fixture.SqliteStorage.SetDisplayName(clientId, displayName);
        }

        _fixture.SqliteStorage.UpdateLastSeen(clientId);
    }

    private void SeedActivity(string clientId)
    {
        _fixture.SqliteStorage.InsertLine(clientId, new ActivityLine
        {
            Start = DateTimeOffset.Parse("2026-12-28T08:00:00.0000000+07:00"),
            End = DateTimeOffset.Parse("2026-12-28T08:05:00.0000000+07:00"),
            Dur = 300,
            State = ComputerState.ActiveApp,
            App = "chrome.exe",
            Title = "Tes hapus PC",
        });
        var dir = Path.Combine(_fixture.DataRoot, clientId);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "activity_2026-12-28.jsonl"),
            "{\"start\":\"2026-12-28T08:00:00.0000000+07:00\",\"end\":\"2026-12-28T08:05:00.0000000+07:00\",\"dur\":300,\"state\":\"active_app\",\"app\":\"chrome.exe\",\"title\":\"Tes hapus PC\"}\n");
    }

    private async Task<string> IssueTokenAsync(string clientId)
    {
        var resp = await _fixture.HttpClient.PostAsJsonAsync("/admin/tokens/issue", new { client_id = clientId });
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("token").GetString()!;
    }

    private async Task<List<string>> ClientIdsAsync()
    {
        var resp = await _fixture.HttpClient.GetAsync("/clients");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return doc.RootElement.EnumerateArray()
            .Select(e => e.GetProperty("client_id").GetString()!).ToList();
    }

    private async Task<List<string>> AuditActionsAsync()
    {
        var resp = await _fixture.HttpClient.GetAsync("/admin/audit");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("entries").EnumerateArray()
            .Select(e => e.GetProperty("action").GetString()!).ToList();
    }

    private async Task<List<string>> TokenClientIdsAsync()
    {
        var resp = await _fixture.HttpClient.GetAsync("/admin/tokens");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("clients").EnumerateArray()
            .Select(e => e.GetString()!).ToList();
    }

    private static async Task<JsonDocument> ReadJson(HttpResponseMessage resp)
        => JsonDocument.Parse(await resp.Content.ReadAsStringAsync());

    private static string Str(JsonElement root, string property)
        => root.GetProperty(property).GetString()!;

    private static HttpClient BearerClient(Uri? baseAddress, string token)
    {
        var client = new HttpClient { BaseAddress = baseAddress };
        client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [Fact]
    public async Task Delete_ExactName_Returns200_RemovesEverything()
    {
        const string id = "delpc-1";
        SeedClient(id, "DESKTOP-DELPC-1", "PC Kantor 1");
        SeedActivity(id);
        var token = await IssueTokenAsync(id);
        Assert.Contains(id, await ClientIdsAsync());

        var resp = await _fixture.HttpClient.PostAsJsonAsync(
            "/admin/clients/delete", new { clientId = id, name = "PC Kantor 1" });

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = await ReadJson(resp);
        Assert.Equal(id, doc.RootElement.GetProperty("client_id").GetString());
        Assert.Equal("PC Kantor 1", doc.RootElement.GetProperty("name").GetString());

        Assert.DoesNotContain(id, await ClientIdsAsync());
        Assert.DoesNotContain(id, await TokenClientIdsAsync());
        Assert.Empty(_fixture.SqliteStorage.GetTimeline(id, "2026-12-28"));
        Assert.False(File.Exists(Path.Combine(_fixture.DataRoot, id, "activity_2026-12-28.jsonl")));
        Assert.False(Directory.Exists(Path.Combine(_fixture.DataRoot, id)));
        Assert.Null(_fixture.SqliteStorage.GetDisplayName(id));
        Assert.Null(_fixture.SqliteStorage.GetDiscoveredHostname(id));
        Assert.Contains(await AuditActionsAsync(), a => a == $"menghapus PC PC Kantor 1 ({id})");

        using var liveClient = BearerClient(_fixture.AnonymousHttpClient.BaseAddress, token);
        var live = await liveClient.PostAsync($"/live/{id}", Phase2TestHelpers.LiveBody());
        Assert.Equal(HttpStatusCode.Unauthorized, live.StatusCode);
    }

    [Fact]
    public async Task Delete_WrongCase_Returns400_NothingDeleted()
    {
        const string id = "delpc-2";
        SeedClient(id, "DESKTOP-DELPC-2", "PC Kantor 2");
        SeedActivity(id);
        var token = await IssueTokenAsync(id);

        var resp = await _fixture.HttpClient.PostAsJsonAsync(
            "/admin/clients/delete", new { clientId = id, name = "pc kantor 2" });

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.Contains(id, await ClientIdsAsync());
        Assert.Contains(id, await TokenClientIdsAsync());
        Assert.Single(_fixture.SqliteStorage.GetTimeline(id, "2026-12-28"));
        Assert.True(File.Exists(Path.Combine(_fixture.DataRoot, id, "activity_2026-12-28.jsonl")));
        Assert.Equal("PC Kantor 2", _fixture.SqliteStorage.GetDisplayName(id));
        Assert.DoesNotContain(await AuditActionsAsync(), a => a.Contains($"({id})", StringComparison.Ordinal));

        using var liveClient = BearerClient(_fixture.AnonymousHttpClient.BaseAddress, token);
        var live = await liveClient.PostAsync($"/live/{id}", Phase2TestHelpers.LiveBody());
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
    }

    [Fact]
    public async Task Delete_EmptyName_Returns400()
    {
        const string id = "delpc-3";
        SeedClient(id, "DESKTOP-DELPC-3", "PC Kantor 3");

        var empty = await _fixture.HttpClient.PostAsJsonAsync(
            "/admin/clients/delete", new { clientId = id, name = "" });
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);

        var missing = await _fixture.HttpClient.PostAsJsonAsync(
            "/admin/clients/delete", new { clientId = id });
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);

        Assert.Contains(id, await ClientIdsAsync());
    }

    [Fact]
    public async Task Delete_UnknownClient_Returns404()
    {
        var resp = await _fixture.HttpClient.PostAsJsonAsync(
            "/admin/clients/delete", new { clientId = "delpc-tidak-ada", name = "PC Hantu" });

        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
    }

    [Fact]
    public async Task Delete_WithoutAdminSession_Returns401()
    {
        const string id = "delpc-5";
        SeedClient(id, "DESKTOP-DELPC-5", "PC Kantor 5");

        var resp = await _fixture.AnonymousHttpClient.PostAsJsonAsync(
            "/admin/clients/delete", new { clientId = id, name = "PC Kantor 5" });

        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        Assert.Contains(id, await ClientIdsAsync());
    }

    [Fact]
    public async Task Delete_WithoutCsrf_Returns403()
    {
        const string id = "delpc-6";
        SeedClient(id, "DESKTOP-DELPC-6", "PC Kantor 6");
        var (cookie, _) = await Phase2TestHelpers.LoginAsync(
            _fixture.AnonymousHttpClient, _fixture.TestAdminPassword);
        using var noCsrf = Phase2TestHelpers.AuthedClient(
            _fixture.AnonymousHttpClient.BaseAddress, cookie, null);

        var resp = await noCsrf.PostAsJsonAsync(
            "/admin/clients/delete", new { clientId = id, name = "PC Kantor 6" });

        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        Assert.Contains(id, await ClientIdsAsync());
    }

    [Fact]
    public async Task Delete_HostnameFallback_Returns200()
    {
        const string id = "delpc-7";
        SeedClient(id, "DESKTOP-DELPC-7", null);

        var resp = await _fixture.HttpClient.PostAsJsonAsync(
            "/admin/clients/delete", new { clientId = id, name = "DESKTOP-DELPC-7" });

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.DoesNotContain(id, await ClientIdsAsync());
        Assert.Contains(await AuditActionsAsync(), a => a == $"menghapus PC DESKTOP-DELPC-7 ({id})");
    }

    [Fact]
    public async Task Delete_UnnamedPc_Returns200()
    {
        const string id = "delpc-8";
        SeedClient(id, null, null);

        var resp = await _fixture.HttpClient.PostAsJsonAsync(
            "/admin/clients/delete", new { clientId = id, name = "PC belum bernama" });

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.DoesNotContain(id, await ClientIdsAsync());
        Assert.Contains(await AuditActionsAsync(), a => a == $"menghapus PC PC belum bernama ({id})");
    }

    [Fact]
    public async Task Delete_SyntheticHostname_IsNotAName()
    {
        // Hostname = 8 karakter pertama client_id (default merge frontend)
        // bukan nama — nama pembandingnya "PC belum bernama", bukan potongan ID.
        const string id = "delpc-9-abcdef";
        SeedClient(id, "delpc-9-", null);

        var wrong = await _fixture.HttpClient.PostAsJsonAsync(
            "/admin/clients/delete", new { clientId = id, name = "delpc-9-" });
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);

        var right = await _fixture.HttpClient.PostAsJsonAsync(
            "/admin/clients/delete", new { clientId = id, name = "PC belum bernama" });
        Assert.Equal(HttpStatusCode.OK, right.StatusCode);
    }

    [Fact]
    public async Task Delete_ThenRepairSameName_WorksAsNewClient()
    {
        var issued = await _fixture.HttpClient.PostAsJsonAsync(
            "/admin/pairing/issue", new { pc_name = "pc-del-repair" });
        Assert.Equal(HttpStatusCode.Created, issued.StatusCode);
        string code;
        string oldClientId;
        using (var doc = await ReadJson(issued))
        {
            code = Str(doc.RootElement, "code");
            oldClientId = Str(doc.RootElement, "client_id");
        }

        var verify = await _fixture.AnonymousHttpClient.PostAsJsonAsync(
            "/pairing/verify", new { pc_name = "pc-del-repair", code });
        Assert.Equal(HttpStatusCode.OK, verify.StatusCode);
        SeedClient(oldClientId, "pc-del-repair", null);
        var namesFile = Path.Combine(_fixture.DataRoot, "pairing-names.json");
        Assert.Contains("pc-del-repair", await File.ReadAllTextAsync(namesFile));

        var deleted = await _fixture.HttpClient.PostAsJsonAsync(
            "/admin/clients/delete", new { clientId = oldClientId, name = "pc-del-repair" });
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        Assert.DoesNotContain(oldClientId, await TokenClientIdsAsync());
        Assert.DoesNotContain("pc-del-repair", await File.ReadAllTextAsync(namesFile));

        var reissued = await _fixture.HttpClient.PostAsJsonAsync(
            "/admin/pairing/issue", new { pc_name = "pc-del-repair" });
        Assert.Equal(HttpStatusCode.Created, reissued.StatusCode);
        string newCode;
        string newClientId;
        using (var doc = await ReadJson(reissued))
        {
            newCode = Str(doc.RootElement, "code");
            newClientId = Str(doc.RootElement, "client_id");
        }

        Assert.NotEqual(oldClientId, newClientId);
        var reverify = await _fixture.AnonymousHttpClient.PostAsJsonAsync(
            "/pairing/verify", new { pc_name = "pc-del-repair", code = newCode });
        Assert.Equal(HttpStatusCode.OK, reverify.StatusCode);
        using var reDoc = await ReadJson(reverify);
        Assert.Equal(newClientId, Str(reDoc.RootElement, "client_id"));
        Assert.Contains(newClientId, await TokenClientIdsAsync());
    }

    [Fact]
    public void EffectivePcName_DisplayNameWins()
    {
        Assert.Equal("PC Kantor", AdminEndpoints.EffectivePcName(
            "aaaaaaaa-1111-2222-3333-444444444444", "  PC Kantor ", "DESKTOP-ASLI"));
    }

    [Fact]
    public void EffectivePcName_HostnameFallback()
    {
        Assert.Equal("DESKTOP-ASLI", AdminEndpoints.EffectivePcName(
            "aaaaaaaa-1111-2222-3333-444444444444", null, "DESKTOP-ASLI"));
    }

    [Fact]
    public void EffectivePcName_SyntheticHostnameIgnored()
    {
        Assert.Equal("PC belum bernama", AdminEndpoints.EffectivePcName(
            "aaaaaaaa-1111-2222-3333-444444444444", null, "aaaaaaaa"));
    }

    [Fact]
    public void EffectivePcName_NoName()
    {
        Assert.Equal("PC belum bernama", AdminEndpoints.EffectivePcName(
            "aaaaaaaa-1111-2222-3333-444444444444", null, null));
        Assert.Equal("PC belum bernama", AdminEndpoints.EffectivePcName(
            "aaaaaaaa-1111-2222-3333-444444444444", "   ", null));
    }
}
