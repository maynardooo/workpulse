using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using WorkPulse.Server.Storage;
using Xunit;

namespace WorkPulse.Server.Tests;

/// <summary>
/// Tes ganti nama tampilan (alias) client — POST /clients/{id}/rename.
/// Alias HANYA nama tampilan di dashboard (tabel client_display_names),
/// bukan hostname Windows. Tes HTTP memakai TestFixture (server + middleware
/// login sungguhan); tiap tes memakai client_id sendiri supaya tidak saling
/// mengotori (satu fixture/DB dipakai bersama dalam satu class).
/// </summary>
public class RenameTests : IClassFixture<TestFixture>
{
    private readonly TestFixture _fixture;

    public RenameTests(TestFixture fixture)
    {
        _fixture = fixture;
    }

    private void SeedDiscovered(string clientId, string hostname)
    {
        _fixture.SqliteStorage.UpsertDiscovered(clientId, hostname, "10.0.0.50", "1.0.0.0");
    }

    private static async Task<JsonDocument> ReadJson(HttpResponseMessage resp)
        => JsonDocument.Parse(await resp.Content.ReadAsStringAsync());

    [Fact]
    public async Task Rename_SetAlias_Returns200_AndEffectiveName()
    {
        const string id = "rename-1";
        SeedDiscovered(id, "DESKTOP-RENAME-1");

        var resp = await _fixture.HttpClient.PostAsJsonAsync($"/clients/{id}/rename", new { display_name = "PC Kantor 1" });

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = await ReadJson(resp);
        Assert.Equal(id, doc.RootElement.GetProperty("client_id").GetString());
        Assert.Equal("PC Kantor 1", doc.RootElement.GetProperty("display_name").GetString());
        Assert.Equal("PC Kantor 1", doc.RootElement.GetProperty("effective_name").GetString());
        Assert.Equal("PC Kantor 1", _fixture.SqliteStorage.GetDisplayName(id));
    }

    [Fact]
    public async Task Rename_TrimsWhitespace()
    {
        const string id = "rename-2";
        SeedDiscovered(id, "DESKTOP-RENAME-2");

        var resp = await _fixture.HttpClient.PostAsJsonAsync($"/clients/{id}/rename", new { display_name = "  PC Dua  " });

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = await ReadJson(resp);
        Assert.Equal("PC Dua", doc.RootElement.GetProperty("display_name").GetString());
        Assert.Equal("PC Dua", doc.RootElement.GetProperty("effective_name").GetString());
    }

    [Fact]
    public async Task Rename_ChangeAlias_Overwrites()
    {
        const string id = "rename-3";
        SeedDiscovered(id, "DESKTOP-RENAME-3");

        var first = await _fixture.HttpClient.PostAsJsonAsync($"/clients/{id}/rename", new { display_name = "Satu" });
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var second = await _fixture.HttpClient.PostAsJsonAsync($"/clients/{id}/rename", new { display_name = "Dua" });

        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        using var doc = await ReadJson(second);
        Assert.Equal("Dua", doc.RootElement.GetProperty("display_name").GetString());
        Assert.Equal("Dua", doc.RootElement.GetProperty("effective_name").GetString());
        Assert.Equal("Dua", _fixture.SqliteStorage.GetDisplayName(id));
    }

    [Fact]
    public async Task Rename_EmptyString_DeletesAlias()
    {
        const string id = "rename-4";
        SeedDiscovered(id, "DESKTOP-RENAME-4");
        var set = await _fixture.HttpClient.PostAsJsonAsync($"/clients/{id}/rename", new { display_name = "PC Sementara" });
        Assert.Equal(HttpStatusCode.OK, set.StatusCode);

        var resp = await _fixture.HttpClient.PostAsJsonAsync($"/clients/{id}/rename", new { display_name = "   " });

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = await ReadJson(resp);
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("display_name").ValueKind);
        // Kembali ke hostname.
        Assert.Equal("DESKTOP-RENAME-4", doc.RootElement.GetProperty("effective_name").GetString());
        Assert.Null(_fixture.SqliteStorage.GetDisplayName(id));
    }

    [Fact]
    public async Task Rename_TooLong_Returns400()
    {
        const string id = "rename-5";
        SeedDiscovered(id, "DESKTOP-RENAME-5");

        var resp = await _fixture.HttpClient.PostAsJsonAsync(
            $"/clients/{id}/rename", new { display_name = new string('A', 65) });

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        var body = await resp.Content.ReadAsStringAsync();
        Assert.Contains("64", body);
        Assert.Null(_fixture.SqliteStorage.GetDisplayName(id));
    }

    [Fact]
    public async Task Rename_UnknownClient_Returns404()
    {
        var resp = await _fixture.HttpClient.PostAsJsonAsync(
            "/clients/client-tidak-ada/rename", new { display_name = "PC Hantu" });

        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
    }

    [Fact]
    public async Task Rename_WithoutLogin_Returns401()
    {
        const string id = "rename-7";
        SeedDiscovered(id, "DESKTOP-RENAME-7");

        var resp = await _fixture.AnonymousHttpClient.PostAsJsonAsync(
            $"/clients/{id}/rename", new { display_name = "Tidak Boleh" });

        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        Assert.Null(_fixture.SqliteStorage.GetDisplayName(id));
    }

    [Fact]
    public async Task Rename_DisplayName_AppearsInGetClients_AndGetDiscovered()
    {
        const string id = "rename-8";
        SeedDiscovered(id, "DESKTOP-RENAME-8");
        _fixture.SqliteStorage.UpdateLastSeen(id);
        var set = await _fixture.HttpClient.PostAsJsonAsync($"/clients/{id}/rename", new { display_name = "PC Delapan" });
        Assert.Equal(HttpStatusCode.OK, set.StatusCode);

        var clientsResp = await _fixture.HttpClient.GetAsync("/clients");
        Assert.Equal(HttpStatusCode.OK, clientsResp.StatusCode);
        using var clientsDoc = await ReadJson(clientsResp);
        var inClients = clientsDoc.RootElement.EnumerateArray()
            .First(e => e.GetProperty("client_id").GetString() == id);
        Assert.Equal("PC Delapan", inClients.GetProperty("display_name").GetString());
        // GET /clients memang tidak membawa hostname (hanya display_name) —
        // hostname asli dicek di /clients/discovered di bawah.

        var discoveredResp = await _fixture.HttpClient.GetAsync("/clients/discovered");
        Assert.Equal(HttpStatusCode.OK, discoveredResp.StatusCode);
        using var discoveredDoc = await ReadJson(discoveredResp);
        var inDiscovered = discoveredDoc.RootElement.EnumerateArray()
            .First(e => e.GetProperty("client_id").GetString() == id);
        Assert.Equal("PC Delapan", inDiscovered.GetProperty("display_name").GetString());
        Assert.Equal("DESKTOP-RENAME-8", inDiscovered.GetProperty("hostname").GetString());
    }

    [Fact]
    public async Task Rename_MissingField_Returns400()
    {
        const string id = "rename-9";
        SeedDiscovered(id, "DESKTOP-RENAME-9");

        var resp = await _fixture.HttpClient.PostAsJsonAsync($"/clients/{id}/rename", new { });

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public void Rename_Storage_SetGetDelete_RoundTrip()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"workpulse-rename-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        using var storage = new SqliteStorage(Path.Combine(dir, "workpulse.db"));

        Assert.False(storage.ClientExists("storage-1"));
        Assert.Null(storage.GetDisplayName("storage-1"));

        storage.UpsertDiscovered("storage-1", "DESKTOP-STORAGE-1", "10.0.0.51", "1.0.0.0");
        Assert.True(storage.ClientExists("storage-1"));

        storage.SetDisplayName("storage-1", "PC Storage");
        Assert.Equal("PC Storage", storage.GetDisplayName("storage-1"));
        Assert.Equal("PC Storage", storage.GetDisplayNames()["storage-1"]);

        storage.SetDisplayName("storage-1", "PC Storage Baru");
        Assert.Equal("PC Storage Baru", storage.GetDisplayName("storage-1"));

        Assert.True(storage.DeleteDisplayName("storage-1"));
        Assert.Null(storage.GetDisplayName("storage-1"));
        Assert.False(storage.DeleteDisplayName("storage-1"));

        // Client yang hanya pernah upload (tanpa discovery) juga dikenal.
        Assert.False(storage.ClientExists("storage-2"));
        storage.UpdateLastSeen("storage-2");
        Assert.True(storage.ClientExists("storage-2"));
        Assert.Null(storage.GetDiscoveredHostname("storage-2"));
        Assert.Equal("DESKTOP-STORAGE-1", storage.GetDiscoveredHostname("storage-1"));
    }
}
