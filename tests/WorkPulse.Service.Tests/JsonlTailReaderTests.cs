using System;
using System.IO;
using System.Threading.Tasks;
using WorkPulse.Core.Domain;
using WorkPulse.Core.Storage;
using WorkPulse.Service.Uploader;
using Xunit;

namespace WorkPulse.Service.Tests;

/// <summary>
/// Perbaikan 2(b) (audit 2026-12-25, temuan Tinggi): batas waktu fallback
/// Event Log harus akhir record JSONL terakhir, bukan waktu start Service.
/// </summary>
public sealed class JsonlTailReaderTests
{
    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wptail-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static async Task WriteLineAsync(string dir, DateTimeOffset start, DateTimeOffset end, string title = "A")
    {
        using var writer = new JsonLStateWriter(dir);
        await writer.WriteTransitionAsync(
            StateTransition.Create(start, end, ComputerState.ActiveApp, "chrome.exe", title));
    }

    private static void DeleteTempDir(string dir)
    {
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (IOException)
        {
            // Temp dir dibiarkan; tidak menggagalkan test.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public async Task GetLastRecordEndTime_ReturnsEndOfLastLine()
    {
        var dir = CreateTempDir();
        try
        {
            await WriteLineAsync(dir,
                new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.FromHours(7)),
                new DateTimeOffset(2026, 12, 25, 13, 0, 0, TimeSpan.FromHours(7)));
            var expectedEnd = new DateTimeOffset(2026, 12, 25, 15, 30, 0, TimeSpan.FromHours(7));
            await WriteLineAsync(dir,
                new DateTimeOffset(2026, 12, 25, 13, 0, 0, TimeSpan.FromHours(7)),
                expectedEnd, title: "B");

            var reader = new JsonlTailReader();

            Assert.Equal(expectedEnd, reader.GetLastRecordEndTime(dir));
        }
        finally
        {
            DeleteTempDir(dir);
        }
    }

    [Fact]
    public async Task GetLastRecordEndTime_PicksLatestDateFile()
    {
        var dir = CreateTempDir();
        try
        {
            await WriteLineAsync(dir,
                new DateTimeOffset(2026, 12, 24, 19, 0, 0, TimeSpan.FromHours(7)),
                new DateTimeOffset(2026, 12, 24, 20, 0, 0, TimeSpan.FromHours(7)));
            var expectedEnd = new DateTimeOffset(2026, 12, 25, 9, 0, 0, TimeSpan.FromHours(7));
            await WriteLineAsync(dir,
                new DateTimeOffset(2026, 12, 25, 8, 0, 0, TimeSpan.FromHours(7)),
                expectedEnd);

            var reader = new JsonlTailReader();

            Assert.Equal(expectedEnd, reader.GetLastRecordEndTime(dir));
        }
        finally
        {
            DeleteTempDir(dir);
        }
    }

    [Fact]
    public async Task GetLastRecordEndTime_SkipsPartialTailLine()
    {
        var dir = CreateTempDir();
        try
        {
            var expectedEnd = new DateTimeOffset(2026, 12, 25, 15, 30, 0, TimeSpan.FromHours(7));
            await WriteLineAsync(dir,
                new DateTimeOffset(2026, 12, 25, 15, 0, 0, TimeSpan.FromHours(7)),
                expectedEnd);
            // Baris parsial tanpa '\n' (tulisan Service yang belum selesai).
            File.AppendAllText(
                Path.Combine(dir, "activity_2026-12-25.jsonl"),
                "{\"start\":\"2026-12-25T15:30:00+07:00\",\"end\":\"2026-12-25T15:45:00+07:00\"");

            var reader = new JsonlTailReader();

            Assert.Equal(expectedEnd, reader.GetLastRecordEndTime(dir));
        }
        finally
        {
            DeleteTempDir(dir);
        }
    }

    [Fact]
    public async Task GetLastRecordEndTime_SkipsCorruptLinesBackwards()
    {
        var dir = CreateTempDir();
        try
        {
            var expectedEnd = new DateTimeOffset(2026, 12, 25, 15, 30, 0, TimeSpan.FromHours(7));
            await WriteLineAsync(dir,
                new DateTimeOffset(2026, 12, 25, 15, 0, 0, TimeSpan.FromHours(7)),
                expectedEnd);
            var path = Path.Combine(dir, "activity_2026-12-25.jsonl");
            File.AppendAllText(path, "bukan json sama sekali\n");
            File.AppendAllText(path, "{\"start\":\"2026-12-25T15:30:00+07:00\"}\n");
            File.AppendAllText(path, "{\"start\":\"2026-12-25T15:30:00+07:00\",\"end\":");

            var reader = new JsonlTailReader();

            Assert.Equal(expectedEnd, reader.GetLastRecordEndTime(dir));
        }
        finally
        {
            DeleteTempDir(dir);
        }
    }

    [Fact]
    public void GetLastRecordEndTime_ReturnsNull_WhenNoFiles()
    {
        var dir = CreateTempDir();
        try
        {
            var reader = new JsonlTailReader();

            Assert.Null(reader.GetLastRecordEndTime(dir));
            Assert.Null(reader.GetLastRecordEndTime(Path.Combine(dir, "tidak-ada")));
        }
        finally
        {
            DeleteTempDir(dir);
        }
    }

    [Fact]
    public void GetLastRecordEndTime_ReturnsNull_WhenOnlyPartialLine()
    {
        var dir = CreateTempDir();
        try
        {
            File.WriteAllText(
                Path.Combine(dir, "activity_2026-12-25.jsonl"),
                "{\"start\":\"2026-12-25T15:30:00+07:00\"");

            var reader = new JsonlTailReader();

            Assert.Null(reader.GetLastRecordEndTime(dir));
        }
        finally
        {
            DeleteTempDir(dir);
        }
    }
}
