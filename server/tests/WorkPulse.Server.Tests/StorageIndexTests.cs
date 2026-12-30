using Microsoft.Data.Sqlite;
using WorkPulse.Server.Models;
using WorkPulse.Server.Storage;
using Xunit;

namespace WorkPulse.Server.Tests;

/// <summary>
/// Fase 1.3 (M-S3): indeks activity_lines dibuat EnsureSchema, idempotent
/// untuk DB baru maupun lama. Bukti perilaku (EXPLAIN QUERY PLAN + waktu)
/// ada di laporan fase, bukan di sini: rencana query adalah detail
/// implementasi SQLite yang rapuh untuk di-pin di tes.
/// </summary>
public class StorageIndexTests
{
    private static readonly string[] ExpectedIndexes =
    {
        "idx_activity_app_end_client_title",
        "idx_activity_app_agg",
    };

    private static HashSet<string> IndexNames(string dbPath)
    {
        using var connection = new SqliteConnection($"Data Source={dbPath}");
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'index' AND tbl_name = 'activity_lines'";
        var names = new HashSet<string>(StringComparer.Ordinal);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            names.Add(reader.GetString(0));
        }
        return names;
    }

    [Fact]
    public void EnsureSchema_CreatesActivityIndexes_OnNewDatabase()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"workpulse-index-test-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(tempRoot);
            var dbPath = Path.Combine(tempRoot, "workpulse.db");
            using (var sqlite = new SqliteStorage(dbPath))
            {
            }

            var names = IndexNames(dbPath);
            foreach (var expected in ExpectedIndexes)
            {
                Assert.Contains(expected, names);
            }
        }
        finally
        {
            try { Directory.Delete(tempRoot, true); } catch { }
        }
    }

    [Fact]
    public void EnsureSchema_IndexesAreIdempotent_OnExistingDatabase()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"workpulse-index-test-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(tempRoot);
            var dbPath = Path.Combine(tempRoot, "workpulse.db");

            // Buka tiga kali (DB baru, lalu dua kali "DB lama"): tidak boleh
            // melempar dan tidak boleh menduplikasi indeks.
            using (var first = new SqliteStorage(dbPath))
            {
            }
            using (var second = new SqliteStorage(dbPath))
            {
            }
            using (var third = new SqliteStorage(dbPath))
            {
            }

            var names = IndexNames(dbPath);
            foreach (var expected in ExpectedIndexes)
            {
                Assert.Contains(expected, names);
            }
            Assert.Equal(ExpectedIndexes.Length, names.Count(n => n.StartsWith("idx_activity_", StringComparison.Ordinal)));
        }
        finally
        {
            try { Directory.Delete(tempRoot, true); } catch { }
        }
    }

    [Fact]
    public void Queries_ReturnSameResults_WithIndexes()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"workpulse-index-test-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(tempRoot);
            var dbPath = Path.Combine(tempRoot, "workpulse.db");
            using var sqlite = new SqliteStorage(dbPath);
            var clientId = "test-client";
            var line = new ActivityLine
            {
                Start = DateTimeOffset.Parse("2026-12-27T08:00:00.0000000+07:00"),
                End = DateTimeOffset.Parse("2026-12-27T08:00:25.0000000+07:00"),
                Dur = 25,
                State = ComputerState.ActiveApp,
                App = "chrome.exe",
                Title = "Judul tes"
            };
            Assert.True(sqlite.InsertLine(clientId, line));

            Assert.Single(sqlite.GetTimeline(clientId, "2026-12-27"));
            Assert.NotNull(sqlite.GetLatestToday(clientId, "2026-12-27"));
            var inventory = sqlite.GetInventoryAll();
            Assert.Single(inventory);
            Assert.Equal("chrome.exe", inventory[0].App);
            Assert.Single(inventory[0].SampleTitles);
            Assert.Single(sqlite.GetInventoryByClient());
        }
        finally
        {
            try { Directory.Delete(tempRoot, true); } catch { }
        }
    }
}
