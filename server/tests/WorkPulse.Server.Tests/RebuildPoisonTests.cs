using System.Text;
using Microsoft.Extensions.Logging;
using WorkPulse.Server.Models;
using WorkPulse.Server.Storage;
using Xunit;

namespace WorkPulse.Server.Tests;

/// <summary>
/// Tes H-S2 (audit 26 Des 2026): satu baris JSONL beracun tidak boleh
/// menggagalkan start server. RebuildFromJsonl harus melewati baris beracun
/// (state tak dikenal, app null, JSON rusak) sambil mencatatnya ke log,
/// dan baris yang baik tetap dimuat.
/// </summary>
public class RebuildPoisonTests
{
    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public List<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(this);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger : ILogger
        {
            private readonly CapturingLoggerProvider _provider;

            public CapturingLogger(CapturingLoggerProvider provider)
            {
                _provider = provider;
            }

            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (_provider.Messages)
                {
                    _provider.Messages.Add($"{logLevel}: {formatter(state, exception)}");
                }
            }
        }
    }

    private static (string TempRoot, string ClientDir, string JsonlPath, string DbPath) SetupPoisonJsonl()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"workpulse-poison-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        var clientId = "test-client";
        var date = "2026-12-23";
        var clientDir = Path.Combine(tempRoot, clientId);
        Directory.CreateDirectory(clientDir);
        var jsonlPath = Path.Combine(clientDir, $"activity_{date}.jsonl");
        // Urutan sengaja: baris baik, 3 racun berbeda, baris baik lagi —
        // rebuild harus melewati racun di tengah dan tetap memuat keduanya.
        var jsonl = string.Join("\n", new[]
        {
            """{"start":"2026-12-23T08:00:00.0000000+07:00","end":"2026-12-23T08:00:10.0000000+07:00","dur":10,"state":"active_app","app":"good.exe","title":"good 1"}""",
            """{"start":"2026-12-23T08:00:10.0000000+07:00","end":"2026-12-23T08:00:20.0000000+07:00","dur":10,"state":99,"app":"bad.exe","title":"poison state numerik"}""",
            """{"start":"2026-12-23T08:00:20.0000000+07:00","end":"2026-12-23T08:00:30.0000000+07:00","dur":10,"state":"active_app","app":null,"title":"poison app null"}""",
            """{bukan json""",
            """{"start":"2026-12-23T08:00:30.0000000+07:00","end":"2026-12-23T08:00:40.0000000+07:00","dur":10,"state":"bogus_state","app":"bad.exe","title":"poison state string"}""",
            """{"start":"2026-12-23T08:00:40.0000000+07:00","end":"2026-12-23T08:00:50.0000000+07:00","dur":10,"state":"desktop_idle","app":"good2.exe","title":"good 2"}""",
        });
        File.WriteAllText(jsonlPath, jsonl + "\n", Encoding.UTF8);
        return (tempRoot, clientDir, jsonlPath, Path.Combine(tempRoot, "workpulse.db"));
    }

    [Fact]
    public void RebuildFromJsonl_PoisonLines_Skipped_GoodLinesLoaded()
    {
        var (tempRoot, _, _, dbPath) = SetupPoisonJsonl();
        try
        {
            using var sqlite = new SqliteStorage(dbPath);

            // Sebelum perbaikan: state 99 lolos deserialize lalu meledak di
            // StateToString -> InsertLinesBulk rollback + rethrow -> crash.
            var ex = Record.Exception(() => sqlite.RebuildFromJsonl(tempRoot));
            Assert.Null(ex);

            var timeline = sqlite.GetTimeline("test-client", "2026-12-23");
            Assert.Equal(2, timeline.Count);
            Assert.Contains(timeline, l => l.App == "good.exe");
            Assert.Contains(timeline, l => l.App == "good2.exe");
            Assert.DoesNotContain(timeline, l => l.App == "bad.exe");
        }
        finally
        {
            try { Directory.Delete(tempRoot, true); } catch { }
        }
    }

    [Fact]
    public void RebuildFromJsonl_PoisonLines_LoggedAsWarnings()
    {
        var (tempRoot, _, _, dbPath) = SetupPoisonJsonl();
        try
        {
            var provider = new CapturingLoggerProvider();
            using var loggerFactory = LoggerFactory.Create(b => b.AddProvider(provider));
            using var sqlite = new SqliteStorage(dbPath, loggerFactory.CreateLogger<SqliteStorage>());

            sqlite.RebuildFromJsonl(tempRoot);

            // 4 baris beracun: state 99, app null, JSON rusak, state string tak dikenal.
            var skipped = provider.Messages.Count(m => m.Contains("dilewati"));
            Assert.True(skipped >= 4, $"diharapkan >= 4 baris dilewati tercatat, dapat {skipped}: {string.Join(" | ", provider.Messages)}");
        }
        finally
        {
            try { Directory.Delete(tempRoot, true); } catch { }
        }
    }

    [Fact]
    public void InsertLinesBulk_PoisonLine_Skipped_OthersInserted()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"workpulse-bulk-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(tempRoot);
            var dbPath = Path.Combine(tempRoot, "workpulse.db");
            using var sqlite = new SqliteStorage(dbPath);

            var good1 = new ActivityLine
            {
                Start = DateTimeOffset.Parse("2026-12-23T08:00:00.0000000+07:00"),
                End = DateTimeOffset.Parse("2026-12-23T08:00:10.0000000+07:00"),
                Dur = 10,
                State = ComputerState.ActiveApp,
                App = "good.exe",
                Title = "good 1",
            };
            var poison = new ActivityLine
            {
                Start = DateTimeOffset.Parse("2026-12-23T08:00:10.0000000+07:00"),
                End = DateTimeOffset.Parse("2026-12-23T08:00:20.0000000+07:00"),
                Dur = 10,
                State = (ComputerState)99,
                App = "bad.exe",
                Title = "poison",
            };
            var good2 = new ActivityLine
            {
                Start = DateTimeOffset.Parse("2026-12-23T08:00:20.0000000+07:00"),
                End = DateTimeOffset.Parse("2026-12-23T08:00:30.0000000+07:00"),
                Dur = 10,
                State = ComputerState.DesktopIdle,
                App = "good2.exe",
                Title = "good 2",
            };

            // Sebelum perbaikan: satu baris beracun me-rollback seluruh bulk.
            var ex = Record.Exception(() => sqlite.InsertLinesBulk("test-client", new[] { good1, poison, good2 }));
            Assert.Null(ex);

            var timeline = sqlite.GetTimeline("test-client", "2026-12-23");
            Assert.Equal(2, timeline.Count);
            Assert.DoesNotContain(timeline, l => l.App == "bad.exe");
        }
        finally
        {
            try { Directory.Delete(tempRoot, true); } catch { }
        }
    }
}
