using System.IO.Pipes;
using System.Text.Json;
using MonitoringKantor.Browser;
using Xunit;

namespace MonitoringKantor.Agent.Tests;

public sealed class BrowserPipeServerTests
{
    [Fact]
    public async Task PipeServer_MenerimaDuaBrowserPadaWindows()
    {
        if (!OperatingSystem.IsWindows()) return;
        var pipeName = $"MonitoringKantor.Browser.Test.{Guid.NewGuid():N}";
        var cache = new BrowserStateCache();
        using var cts = new CancellationTokenSource();
        var serverTask = new BrowserPipeServer(pipeName, cache).RunAsync(cts.Token);
        using var chrome = await ConnectAsync(pipeName, cts.Token);
        using var edge = await ConnectAsync(pipeName, cts.Token);
        await WriteSnapshotAsync(chrome, BrowserKind.Chrome, cts.Token);
        await WriteSnapshotAsync(edge, BrowserKind.Edge, cts.Token);
        Assert.True(await ReadAcceptedAsync(chrome, cts.Token));
        Assert.True(await ReadAcceptedAsync(edge, cts.Token));
        Assert.NotNull(cache.Get(BrowserKind.Chrome));
        Assert.NotNull(cache.Get(BrowserKind.Edge));
        cts.Cancel();
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static async Task<NamedPipeClientStream> ConnectAsync(string pipeName, CancellationToken token)
    {
        var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try { await client.ConnectAsync(5000, token); return client; }
        catch { await client.DisposeAsync(); throw; }
    }

    private static async Task WriteSnapshotAsync(Stream stream, BrowserKind browser, CancellationToken token)
    {
        var snapshot = new BrowserSnapshot
        {
            SessionId = $"session-{browser}",
            Sequence = 1,
            Browser = browser,
            SentAt = DateTimeOffset.UtcNow,
            ActiveTab = new BrowserTabSnapshot { TabId = 1, WindowId = 1, Url = "https://contoh.invalid/", Title = "Contoh" }
        };
        await LengthPrefixedFraming.WriteAsync(stream, BrowserProtocolSerializer.SerializeSnapshot(snapshot), token);
    }

    private static async Task<bool> ReadAcceptedAsync(Stream stream, CancellationToken token)
    {
        var frame = await LengthPrefixedFraming.ReadAsync(stream, token);
        Assert.NotNull(frame);
        using var json = JsonDocument.Parse(frame.Value);
        return json.RootElement.GetProperty("accepted").GetBoolean();
    }
}
