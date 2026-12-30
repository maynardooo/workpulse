using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using WorkPulse.Server.Models;
using WorkPulse.Server.Services;
using WorkPulse.Server.Storage;
using Xunit;

namespace WorkPulse.Server.Tests;

/// <summary>
/// Fase 1.4 (M-O4): retensi 90 hari — hapus dari JSONL (sumber kebenaran)
/// DAN SQLite (read-model), supaya rebuild tidak menghidupkan data lama.
/// `now` tetap (2026-12-27T12:00:00Z) supaya cutoff deterministik:
/// cutoff = 2026-09-28T12:00:00Z.
/// </summary>
public class RetentionTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-27T12:00:00.0000000+00:00");
    private const string ClientId = "retention-client";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) }
    };

    private static ActivityLine Line(string startIso, string title) => new()
    {
        Start = DateTimeOffset.Parse(startIso),
        End = DateTimeOffset.Parse(startIso).AddSeconds(25),
        Dur = 25,
        State = ComputerState.ActiveApp,
        App = "chrome.exe",
        Title = title
    };

    private static void WriteJsonl(string tempRoot, string clientId, string date, params string[] rawLines)
    {
        var clientDir = Path.Combine(tempRoot, clientId);
        Directory.CreateDirectory(clientDir);
        File.WriteAllText(Path.Combine(clientDir, $"activity_{date}.jsonl"), string.Join("\n", rawLines) + "\n");
    }

    private static string LineJson(ActivityLine line) => JsonSerializer.Serialize(line, JsonOptions);

    private sealed class Fixture : IDisposable
    {
        public string TempRoot { get; }
        public SqliteStorage Sqlite { get; }
        public JsonlStorage Jsonl { get; }
        public RetentionService Service { get; }

        public Fixture()
        {
            TempRoot = Path.Combine(Path.GetTempPath(), $"workpulse-retention-test-{Guid.NewGuid():N}");
            Directory.CreateDirectory(TempRoot);
            Sqlite = new SqliteStorage(Path.Combine(TempRoot, "workpulse.db"));
            Jsonl = new JsonlStorage(TempRoot);
            Service = new RetentionService(Sqlite, Jsonl, NullLogger<RetentionService>.Instance, new RetentionOptions(90, true));
        }

        public void Dispose()
        {
            Sqlite.Dispose();
            Jsonl.Dispose();
            try { Directory.Delete(TempRoot, true); } catch { }
        }
    }

    private static void SeedStandardData(Fixture f)
    {
        // Berkas 2026-09-27: 3 baris lama semua -> berkas ikut dihapus.
        WriteJsonl(f.TempRoot, ClientId, "2026-09-27",
            LineJson(Line("2026-09-27T10:00:00.0000000+07:00", "lama-1")),
            LineJson(Line("2026-09-27T11:00:00.0000000+07:00", "lama-2")),
            LineJson(Line("2026-09-27T12:00:00.0000000+07:00", "lama-3")));
        // Berkas 2026-09-28 (campuran): 1 lama, 1 baru, 1 tepat di cutoff.
        WriteJsonl(f.TempRoot, ClientId, "2026-09-28",
            LineJson(Line("2026-09-28T18:00:00.0000000+07:00", "lama-4")),
            LineJson(Line("2026-09-28T19:30:00.0000000+07:00", "baru-1")),
            LineJson(Line("2026-09-28T19:00:00.0000000+07:00", "tepat-cutoff")));
        // Berkas 2026-12-27: 1 baris baru -> tidak disentuh.
        WriteJsonl(f.TempRoot, ClientId, "2026-12-27",
            LineJson(Line("2026-12-27T10:00:00.0000000+07:00", "baru-2")));

        f.Sqlite.RebuildFromJsonl(f.TempRoot);
    }

    [Fact]
    public async Task Sweep_DeletesOldLines_KeepsNewLines_InBothStores()
    {
        using var f = new Fixture();
        SeedStandardData(f);

        var result = await f.Service.SweepAsync(Now);

        Assert.Equal(4, result.SqliteRowsDeleted);
        Assert.Equal(1, result.JsonlFilesDeleted);
        Assert.Equal(1, result.JsonlFilesRewritten);
        Assert.Equal(4, result.JsonlLinesDeleted);
        Assert.Equal(0, result.JsonlLinesKeptUnparseable);

        // SQLite: data lama hilang, data baru utuh.
        Assert.Empty(f.Sqlite.GetTimeline(ClientId, "2026-09-27"));
        var sept28 = f.Sqlite.GetTimeline(ClientId, "2026-09-28");
        Assert.Equal(2, sept28.Count);
        Assert.DoesNotContain(sept28, l => l.Title == "lama-4");
        Assert.Contains(sept28, l => l.Title == "baru-1");
        Assert.Contains(sept28, l => l.Title == "tepat-cutoff");
        Assert.Single(f.Sqlite.GetTimeline(ClientId, "2026-12-27"));

        // JSONL: berkas lama hilang, berkas campuran ditulis ulang,
        // berkas baru tidak disentuh.
        var clientDir = Path.Combine(f.TempRoot, ClientId);
        Assert.False(File.Exists(Path.Combine(clientDir, "activity_2026-09-27.jsonl")));
        var sept28Text = File.ReadAllText(Path.Combine(clientDir, "activity_2026-09-28.jsonl"));
        Assert.DoesNotContain("lama-4", sept28Text);
        Assert.Contains("baru-1", sept28Text);
        Assert.Contains("tepat-cutoff", sept28Text);
        Assert.Contains("baru-2", File.ReadAllText(Path.Combine(clientDir, "activity_2026-12-27.jsonl")));
    }

    [Fact]
    public async Task Sweep_LineExactlyAtCutoff_IsKept()
    {
        using var f = new Fixture();
        // start == cutoff persis (2026-09-28T12:00:00Z): syarat hapus
        // adalah start < cutoff (ketat), jadi baris ini dipertahankan.
        WriteJsonl(f.TempRoot, ClientId, "2026-09-28",
            LineJson(Line("2026-09-28T19:00:00.0000000+07:00", "tepat-cutoff")));
        f.Sqlite.RebuildFromJsonl(f.TempRoot);

        var result = await f.Service.SweepAsync(Now);

        Assert.Equal(0, result.SqliteRowsDeleted);
        Assert.Equal(0, result.JsonlLinesDeleted);
        Assert.Single(f.Sqlite.GetTimeline(ClientId, "2026-09-28"));
    }

    [Fact]
    public async Task RebuildAfterRetention_DoesNotResurrectOldData()
    {
        using var f = new Fixture();
        SeedStandardData(f);
        await f.Service.SweepAsync(Now);

        // Rebuild penuh dari JSONL — data lama tidak boleh kembali.
        f.Sqlite.RebuildFromJsonl(f.TempRoot);

        Assert.Empty(f.Sqlite.GetTimeline(ClientId, "2026-09-27"));
        Assert.Equal(2, f.Sqlite.GetTimeline(ClientId, "2026-09-28").Count);
        Assert.Single(f.Sqlite.GetTimeline(ClientId, "2026-12-27"));
    }

    [Fact]
    public async Task Sweep_DoesNotTouchNonActivityData()
    {
        using var f = new Fixture();
        SeedStandardData(f);
        f.Sqlite.SetLiveIntervalMs(ClientId, 2000);
        f.Sqlite.SetDisplayName(ClientId, "PC Arsip");
        f.Sqlite.SetAgentVersion(ClientId, "1.0.0.0", Now);
        f.Sqlite.UpsertAppRule("app", "test.exe", "kerja");
        f.Sqlite.UpdateLastSeen(ClientId);
        f.Sqlite.UpsertDiscovered(ClientId, "host-arsip", "10.0.0.2", "1.0.0.0");

        await f.Service.SweepAsync(Now);

        Assert.Equal(2000, f.Sqlite.GetLiveIntervalMs(ClientId));
        Assert.Equal("PC Arsip", f.Sqlite.GetDisplayName(ClientId));
        Assert.Equal("1.0.0.0", f.Sqlite.GetAgentVersion(ClientId)?.Version);
        Assert.Contains(f.Sqlite.GetAppRules(), r => r.Pattern == "test.exe");
        Assert.Contains(f.Sqlite.GetClientsWithLastSeen(), c => c.ClientId == ClientId);
        Assert.Contains(f.Sqlite.GetDiscoveredClients(), c => c.ClientId == ClientId);
    }

    [Fact]
    public async Task Sweep_KeepsUnparseableLines()
    {
        using var f = new Fixture();
        WriteJsonl(f.TempRoot, ClientId, "2026-09-27",
            "{ini bukan json",
            LineJson(Line("2026-09-27T10:00:00.0000000+07:00", "lama-1")),
            LineJson(Line("2026-09-27T10:00:25.0000000+07:00", "lama-2")));
        // Baris rusak dilewati rebuild; baris lama masuk SQLite.
        f.Sqlite.RebuildFromJsonl(f.TempRoot);
        Assert.Equal(2, f.Sqlite.GetTimeline(ClientId, "2026-09-27").Count);

        var result = await f.Service.SweepAsync(Now);

        // Baris rusak dipertahankan (konservatif), baris lama terhapus,
        // berkas TIDAK ikut dihapus karena masih berisi baris rusak.
        Assert.Equal(2, result.JsonlLinesDeleted);
        Assert.Equal(1, result.JsonlLinesKeptUnparseable);
        Assert.Equal(0, result.JsonlFilesDeleted);
        Assert.Equal(1, result.JsonlFilesRewritten);
        var text = File.ReadAllText(Path.Combine(f.TempRoot, ClientId, "activity_2026-09-27.jsonl"));
        Assert.Contains("{ini bukan json", text);
        Assert.DoesNotContain("lama-1", text);
        Assert.Empty(f.Sqlite.GetTimeline(ClientId, "2026-09-27"));
    }

    [Fact]
    public async Task Sweep_IsIdempotent()
    {
        using var f = new Fixture();
        SeedStandardData(f);

        var first = await f.Service.SweepAsync(Now);
        Assert.Equal(4, first.SqliteRowsDeleted);

        var second = await f.Service.SweepAsync(Now);
        Assert.Equal(0, second.SqliteRowsDeleted);
        Assert.Equal(0, second.JsonlFilesDeleted);
        Assert.Equal(0, second.JsonlFilesRewritten);
        Assert.Equal(0, second.JsonlLinesDeleted);
    }

    [Fact]
    public async Task Sweep_EmptyDataRoot_DeletesNothing()
    {
        using var f = new Fixture();

        var result = await f.Service.SweepAsync(Now);

        Assert.Equal(0, result.SqliteRowsDeleted);
        Assert.Equal(0, result.JsonlFilesDeleted);
        Assert.Equal(0, result.JsonlLinesDeleted);
    }

    [Fact]
    public void RetentionService_RejectsRetentionDaysBelowOne()
    {
        using var f = new Fixture();
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new RetentionService(f.Sqlite, f.Jsonl, NullLogger<RetentionService>.Instance, new RetentionOptions(0, true)));
    }
}
