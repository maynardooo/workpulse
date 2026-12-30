using System.IO;
using WorkPulse.Core.Domain;
using WorkPulse.Core.Storage;
using Xunit;

namespace WorkPulse.Core.Tests;

public sealed class JsonLStateWriterTests : IDisposable
{
    private readonly string _directory;
    private readonly JsonLStateWriter _writer;

    public JsonLStateWriterTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "workpulse-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _writer = new JsonLStateWriter(_directory);
    }

    [Fact]
    public async Task WriteTransition_AppendsOneLinePerTransition()
    {
        var t1 = TestReport.Transition(
            new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.FromHours(7)),
            ComputerState.BootLoginScreen);
        var t2 = TestReport.Transition(
            new DateTimeOffset(2026, 12, 21, 8, 5, 0, TimeSpan.FromHours(7)),
            ComputerState.ActiveApp, "chrome.exe", "Google Chrome");

        await _writer.WriteTransitionAsync(t1);
        await _writer.WriteTransitionAsync(t2);

        var lines = await File.ReadAllLinesAsync(
            Path.Combine(_directory, "activity_2026-12-21.jsonl"));
        Assert.Equal(2, lines.Length);
        Assert.Contains("\"state\":\"boot_login_screen\"", lines[0]);
        Assert.Contains("\"state\":\"active_app\"", lines[1]);
        Assert.Contains("\"dur\":10", lines[0]);
        Assert.Contains("\"dur\":10", lines[1]);
    }

    [Fact]
    public async Task WriteTransition_SnackCaseNaming()
    {
        var t = TestReport.Transition(
            new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.FromHours(7)),
            ComputerState.DesktopIdle);

        await _writer.WriteTransitionAsync(t);

        var line = (await File.ReadAllLinesAsync(
            Path.Combine(_directory, "activity_2026-12-21.jsonl")))[0];
        Assert.Contains("\"start\":", line);
        Assert.Contains("\"end\":", line);
        Assert.Contains("\"dur\":", line);
        Assert.Contains("\"state\":", line);
        Assert.Contains("\"app\":", line);
        Assert.Contains("\"title\":", line);
    }

    [Fact]
    public async Task WriteTransition_DifferentDates_DifferentFiles()
    {
        var t1 = TestReport.Transition(
            new DateTimeOffset(2026, 12, 20, 8, 0, 0, TimeSpan.FromHours(7)),
            ComputerState.BootLoginScreen);
        var t2 = TestReport.Transition(
            new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.FromHours(7)),
            ComputerState.ActiveApp);

        await _writer.WriteTransitionAsync(t1);
        await _writer.WriteTransitionAsync(t2);

        Assert.True(File.Exists(Path.Combine(_directory, "activity_2026-12-20.jsonl")));
        Assert.True(File.Exists(Path.Combine(_directory, "activity_2026-12-21.jsonl")));
    }

    [Fact]
    public async Task WriteTransition_MultipleSequentialWrites_NoDeadlock()
    {
        // Regression test for deadlock fix: multiple sequential writes to same instance
        // must not hang (previously deadlocked due to missing _gate.Release())
        var t1 = TestReport.Transition(
            new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.FromHours(7)),
            ComputerState.BootLoginScreen);
        var t2 = TestReport.Transition(
            new DateTimeOffset(2026, 12, 21, 8, 5, 0, TimeSpan.FromHours(7)),
            ComputerState.ActiveApp, "chrome.exe", "Google Chrome");
        var t3 = TestReport.Transition(
            new DateTimeOffset(2026, 12, 21, 8, 10, 0, TimeSpan.FromHours(7)),
            ComputerState.DesktopIdle);

        await _writer.WriteTransitionAsync(t1);
        await _writer.WriteTransitionAsync(t2);
        await _writer.WriteTransitionAsync(t3);

        var lines = await File.ReadAllLinesAsync(
            Path.Combine(_directory, "activity_2026-12-21.jsonl"));
        Assert.Equal(3, lines.Length);
        Assert.Contains("\"state\":\"boot_login_screen\"", lines[0]);
        Assert.Contains("\"state\":\"active_app\"", lines[1]);
        Assert.Contains("\"state\":\"desktop_idle\"", lines[2]);
    }

    [Fact]
    public async Task WriteTransitionsAsync_CrossMidnightBatch_WritesToBothFiles()
    {
        // Cross-midnight batch: interval ends 23:59, shutdown marker 00:01 next day
        var t1 = TestReport.Transition(
            new DateTimeOffset(2026, 12, 20, 23, 59, 0, TimeSpan.FromHours(7)),
            ComputerState.ActiveApp, "chrome.exe", "Working late");
        var t2 = TestReport.Transition(
            new DateTimeOffset(2026, 12, 21, 0, 1, 0, TimeSpan.FromHours(7)),
            ComputerState.Shutdown, "SYSTEM", "System Shutdown");

        await _writer.WriteTransitionsAsync(new[] { t1, t2 });

        var file1 = Path.Combine(_directory, "activity_2026-12-20.jsonl");
        var file2 = Path.Combine(_directory, "activity_2026-12-21.jsonl");

        Assert.True(File.Exists(file1));
        Assert.True(File.Exists(file2));

        var lines1 = await File.ReadAllLinesAsync(file1);
        var lines2 = await File.ReadAllLinesAsync(file2);

        Assert.Single(lines1);
        Assert.Contains("\"state\":\"active_app\"", lines1[0]);
        Assert.Contains("Working late", lines1[0]);

        Assert.Single(lines2);
        Assert.Contains("\"state\":\"shutdown\"", lines2[0]);
    }

    public void Dispose()
    {
        _writer.Dispose();
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, true);
    }
}