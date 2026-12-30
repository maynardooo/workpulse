using System.Collections.Concurrent;
using WorkPulse.Server.Models;
using WorkPulse.Server.Storage;
using Xunit;

namespace WorkPulse.Server.Tests;

/// <summary>
/// Regresi bug 2026-12-25: GET /clients, /latest dan /timeline 500 dengan
/// NullReferenceException di SqliteConnection.RemoveCommand saat ingest
/// (tulis) bertabrakan dengan baca di thread berbeda. SqliteStorage adalah
/// singleton dengan SATU SqliteConnection yang dipakai bersama; koneksi
/// Microsoft.Data.Sqlite tidak thread-safe, jadi semua operasi storage
/// harus diserialisasi. Tes ini meniru pola produksi: dashboard polling
/// baca tiap 2 detik sementara uploader menulis batch interval.
/// </summary>
public class StorageConcurrencyTests
{
    private static ActivityLine MakeLine(int i, DateTimeOffset baseTime) => new()
    {
        Start = baseTime.AddSeconds(i * 10),
        End = baseTime.AddSeconds(i * 10 + 5),
        Dur = 5,
        State = ComputerState.ActiveApp,
        App = "chrome.exe",
        Title = $"Uji konkuren {i}"
    };

    [Fact]
    public async Task Sqlite_BacaDanTulisBersamaan_TanpaException()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"workpulse-concurrency-test-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(tempRoot);
            var dbPath = Path.Combine(tempRoot, "workpulse.db");
            using var sqlite = new SqliteStorage(dbPath);

            const string clientId = "concurrency-client";
            const string date = "2026-12-25";
            var baseTime = new DateTimeOffset(2026, 12, 25, 0, 0, 0, TimeSpan.FromHours(7));

            // Seed: 200 baris supaya reader menahan DataReader terbuka lebih lama
            // (jendela tabrakan lebih lebar, seperti timeline hari penuh di produksi).
            for (var i = 0; i < 200; i++)
            {
                sqlite.InsertLine(clientId, MakeLine(i, baseTime));
            }
            sqlite.UpdateLastSeen(clientId);
            sqlite.UpsertDiscovered(clientId, "DESKTOP-TEST", "10.0.0.99", "1.0.0");
            sqlite.SetLiveIntervalMs(clientId, 2000);

            var errors = new ConcurrentBag<Exception>();
            var deadline = DateTime.UtcNow.AddSeconds(5);
            var writeCounter = 0;

            var workers = new List<Task>();

            // 8 thread baca: campuran keempat endpoint baca + config.
            for (var r = 0; r < 8; r++)
            {
                var readerId = r;
                workers.Add(Task.Run(() =>
                {
                    while (DateTime.UtcNow < deadline)
                    {
                        try
                        {
                            switch (readerId % 4)
                            {
                                case 0:
                                    _ = sqlite.GetClientsWithLastSeen();
                                    break;
                                case 1:
                                    _ = sqlite.GetLatestToday(clientId, date);
                                    break;
                                case 2:
                                    _ = sqlite.GetTimeline(clientId, date);
                                    break;
                                default:
                                    _ = sqlite.GetDiscoveredClients();
                                    _ = sqlite.GetLiveIntervalMs(clientId);
                                    break;
                            }
                        }
                        catch (Exception ex)
                        {
                            errors.Add(ex);
                        }
                    }
                }));
            }

            // 2 thread tulis: ingest (InsertLine + UpdateLastSeen) + discovery + config.
            for (var w = 0; w < 2; w++)
            {
                workers.Add(Task.Run(() =>
                {
                    while (DateTime.UtcNow < deadline)
                    {
                        try
                        {
                            var i = Interlocked.Increment(ref writeCounter) + 1000;
                            sqlite.InsertLine(clientId, MakeLine(i, baseTime));
                            sqlite.UpdateLastSeen(clientId);
                            sqlite.UpsertDiscovered(clientId, "DESKTOP-TEST", "10.0.0.99", "1.0.0");
                            sqlite.SetLiveIntervalMs(clientId, 2000);
                        }
                        catch (Exception ex)
                        {
                            errors.Add(ex);
                        }
                    }
                }));
            }

            await Task.WhenAll(workers);

            Assert.True(errors.IsEmpty,
                "Operasi storage bersamaan melempar exception:\n" +
                string.Join("\n", errors.Take(5).Select(e => $"{e.GetType().Name}: {e.Message}")) +
                (errors.Count > 5 ? $"\n... dan {errors.Count - 5} lagi (total {errors.Count})" : ""));

            // Tidak ada tulis yang hilang.
            var timeline = sqlite.GetTimeline(clientId, date);
            Assert.True(timeline.Count >= 200, $"Timeline hanya berisi {timeline.Count} baris, seharusnya >= 200");
        }
        finally
        {
            try { Directory.Delete(tempRoot, true); } catch { }
        }
    }
}
