using System.Text;
using Xunit;

namespace MonitoringKantor.Browser.Tests;

public sealed class BrowserConnectionHandlerTests
{
    [Fact]
    public async Task Handler_MenerimaSnapshotDanMembalasAck()
    {
        var cache = new BrowserStateCache();
        using var stream = new DuplexStream();
        await LengthPrefixedFraming.WriteAsync(stream.Input, BrowserProtocolSerializer.SerializeSnapshot(TestSnapshots.Create()));
        stream.Input.Position = 0;
        await new BrowserConnectionHandler(cache).RunAsync(stream, "test-client");
        Assert.NotNull(cache.Get(BrowserKind.Chrome));
        stream.Output.Position = 0;
        var ack = await LengthPrefixedFraming.ReadAsync(stream.Output);
        Assert.NotNull(ack);
        Assert.Contains("\"accepted\":true", Encoding.UTF8.GetString(ack.Value.Span));
    }

    [Fact]
    public async Task Handler_MenolakJsonTanpaMenelanPesanBerikutnya()
    {
        var cache = new BrowserStateCache();
        using var stream = new DuplexStream();
        await LengthPrefixedFraming.WriteAsync(stream.Input, Encoding.UTF8.GetBytes("not-json"));
        await LengthPrefixedFraming.WriteAsync(stream.Input, BrowserProtocolSerializer.SerializeSnapshot(TestSnapshots.Create()));
        stream.Input.Position = 0;
        await new BrowserConnectionHandler(cache).RunAsync(stream, "test-client");
        Assert.NotNull(cache.Get(BrowserKind.Chrome));
        stream.Output.Position = 0;
        var first = await LengthPrefixedFraming.ReadAsync(stream.Output);
        Assert.Contains("\"accepted\":false", Encoding.UTF8.GetString(first!.Value.Span));
        var second = await LengthPrefixedFraming.ReadAsync(stream.Output);
        Assert.Contains("\"accepted\":true", Encoding.UTF8.GetString(second!.Value.Span));
    }

    [Fact]
    public async Task LatestBuffer_HanyaMenyimpanFrameTerbaru()
    {
        var buffer = new LatestFrameBuffer();
        buffer.Set(new byte[] { 1 });
        buffer.Set(new byte[] { 2, 3 });
        var latest = await buffer.TakeAsync(CancellationToken.None);
        Assert.Equal(new byte[] { 2, 3 }, latest.ToArray());
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(20));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await buffer.TakeAsync(cts.Token));
    }

    [Theory]
    [InlineData("S-1-5-21-123")]
    [InlineData("S-1-5-18")]
    public void PipeName_MengikutiSid(string sid) => Assert.Equal($"MonitoringKantor.Browser.{sid}", BrowserPipeNames.ForUserSid(sid));

    [Fact]
    public void PipeName_MenolakKarakterPath() =>
        Assert.Throws<ArgumentException>(() => BrowserPipeNames.ForUserSid("S-1/../bad"));

    private sealed class DuplexStream : Stream
    {
        public MemoryStream Input { get; } = new();
        public MemoryStream Output { get; } = new();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => Input.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Input.ReadAsync(buffer, cancellationToken);
        public override void Write(byte[] buffer, int offset, int count) => Output.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            Output.WriteAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) { Input.Dispose(); Output.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
