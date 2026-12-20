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

    public void Dispose()
    {
        _writer.Dispose();
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, true);
    }
}