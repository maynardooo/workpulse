using System.IO;
using System.Runtime.Versioning;
using System.Text.Json;
using WorkPulse.Core.Domain;
using WorkPulse.Core.Serialization;
using WorkPulse.Agent.Ipc;
using Xunit;

namespace WorkPulse.Service.Tests;

/// <summary>
/// Test untuk TransitionQueue (antrean offline Agent → Service).
/// Transisi yang gagal terkirim disimpan ke file JSONL dan dikirim ulang saat pipe tersambung.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class TransitionQueueTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _queueFile;

    public TransitionQueueTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "workpulse-queue-test", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _queueFile = Path.Combine(_tempDir, "agent-queue.jsonl");
    }

    [Fact]
    public void Enqueue_SingleTransition_WritesToFile()
    {
        var queue = new TransitionQueue(_tempDir, "test-queue.jsonl");
        var transition = StateTransition.Create(
            new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.FromHours(7)),
            new DateTimeOffset(2026, 12, 21, 8, 5, 0, TimeSpan.FromHours(7)),
            ComputerState.ActiveApp, "chrome.exe", "Google Chrome");

        queue.Enqueue(transition);

        var testFile = Path.Combine(_tempDir, "test-queue.jsonl");
        Assert.True(File.Exists(testFile));
        var lines = File.ReadAllLines(testFile);
        Assert.Single(lines);
        Assert.Contains("\"state\":\"active_app\"", lines[0]);
    }

    [Fact]
    public void Enqueue_SameStateAppTitle_PreMergesIntoOne()
    {
        var queue = new TransitionQueue(_tempDir, "test-merge.jsonl");
        var t1 = StateTransition.Create(
            new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.FromHours(7)),
            new DateTimeOffset(2026, 12, 21, 8, 1, 0, TimeSpan.FromHours(7)),
            ComputerState.ActiveApp, "chrome.exe", "Doc1");
        var t2 = StateTransition.Create(
            new DateTimeOffset(2026, 12, 21, 8, 1, 0, TimeSpan.FromHours(7)),
            new DateTimeOffset(2026, 12, 21, 8, 2, 0, TimeSpan.FromHours(7)),
            ComputerState.ActiveApp, "chrome.exe", "Doc1");

        queue.Enqueue(t1);
        queue.Enqueue(t2);

        var mergeFile = Path.Combine(_tempDir, "test-merge.jsonl");
        var lines = File.ReadAllLines(mergeFile);
        Assert.Single(lines);
        var merged = JsonSerializer.Deserialize<StateTransition>(lines[0], AgentProtocolJsonOptions.Options);
        Assert.NotNull(merged);
        Assert.Equal(new DateTimeOffset(2026, 12, 21, 8, 2, 0, TimeSpan.FromHours(7)), merged.End);
    }

    [Fact]
    public void DequeueAll_ReturnsAllTransitions_InFifoOrder_AndClearsQueue()
    {
        var queue = new TransitionQueue(_tempDir, "test-dequeue.jsonl");
        var t1 = StateTransition.Create(
            new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.FromHours(7)),
            new DateTimeOffset(2026, 12, 21, 8, 1, 0, TimeSpan.FromHours(7)),
            ComputerState.ActiveApp, "app1", "title1");
        var t2 = StateTransition.Create(
            new DateTimeOffset(2026, 12, 21, 8, 1, 0, TimeSpan.FromHours(7)),
            new DateTimeOffset(2026, 12, 21, 8, 2, 0, TimeSpan.FromHours(7)),
            ComputerState.DesktopIdle, "SYSTEM", "");

        queue.Enqueue(t1);
        queue.Enqueue(t2);

        var dequeued = queue.DequeueAll();
        Assert.Equal(2, dequeued.Count);
        Assert.Equal(ComputerState.ActiveApp, dequeued[0].State);
        Assert.Equal(ComputerState.DesktopIdle, dequeued[1].State);

        // Antrean harus dikosongkan setelah dequeue
        Assert.False(queue.HasItems());
    }

    [Fact]
    public void HasItems_ReturnsFalse_WhenQueueEmpty()
    {
        var queue = new TransitionQueue(_tempDir, "test-empty.jsonl");
        Assert.False(queue.HasItems());
    }

    [Fact]
    public void Enqueue_DifferentState_DoesNotMerge()
    {
        var queue = new TransitionQueue(_tempDir, "test-nomerge.jsonl");
        var t1 = StateTransition.Create(
            new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.FromHours(7)),
            new DateTimeOffset(2026, 12, 21, 8, 1, 0, TimeSpan.FromHours(7)),
            ComputerState.ActiveApp, "chrome.exe", "Doc1");
        var t2 = StateTransition.Create(
            new DateTimeOffset(2026, 12, 21, 8, 1, 0, TimeSpan.FromHours(7)),
            new DateTimeOffset(2026, 12, 21, 8, 2, 0, TimeSpan.FromHours(7)),
            ComputerState.DesktopIdle, "SYSTEM", "");

        queue.Enqueue(t1);
        queue.Enqueue(t2);

        var mergeFile = Path.Combine(_tempDir, "test-nomerge.jsonl");
        var lines = File.ReadAllLines(mergeFile);
        Assert.Equal(2, lines.Length);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, true); } catch { }
    }
}