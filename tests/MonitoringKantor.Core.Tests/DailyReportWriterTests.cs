using MonitoringKantor.Core.Domain;
using MonitoringKantor.Core.Storage;
using Xunit;

namespace MonitoringKantor.Core.Tests;

public sealed class DailyReportWriterTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "monitoring-kantor-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task WriteAsync_MenulisNamaBenarDanRoundTrip()
    {
        var path = Path.Combine(_directory, "2026-12-18.json");
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(path, "versi lama");
        using var writer = new DailyReportWriter(_directory);
        await writer.WriteAsync(TestReport.Create(), CancellationToken.None);
        Assert.True(File.Exists(path));
        var restored = DailyReportSerializer.Deserialize(await File.ReadAllTextAsync(path));
        Assert.Equal(86400, restored.Summary.ActiveSeconds);
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
    }

    [Fact]
    public async Task WriteAsync_Paralel_TidakMerusakJson()
    {
        using var writer = new DailyReportWriter(_directory);
        await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => writer.WriteAsync(TestReport.Create(), CancellationToken.None)));
        var path = Assert.Single(Directory.GetFiles(_directory, "*.json"));
        Assert.Equal(86400, DailyReportSerializer.Deserialize(await File.ReadAllTextAsync(path)).Summary.ActiveSeconds);
    }

    [Fact]
    public async Task WriteAsync_Cancellation_Dibatalkan()
    {
        using var writer = new DailyReportWriter(_directory);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writer.WriteAsync(TestReport.Create(), cts.Token));
        Assert.False(Directory.Exists(_directory));
    }

    [Fact]
    public async Task WriteAsync_ErrorIo_MemuatKonteks()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_directory)!);
        await File.WriteAllTextAsync(_directory, "bukan folder");
        using var writer = new DailyReportWriter(_directory);
        var ex = await Assert.ThrowsAsync<IOException>(() => writer.WriteAsync(TestReport.Create(), CancellationToken.None));
        Assert.Contains("2026-12-18", ex.Message, StringComparison.Ordinal);
        Assert.Contains(_directory, ex.Message, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        if (File.Exists(_directory)) File.Delete(_directory);
        else if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }
}
