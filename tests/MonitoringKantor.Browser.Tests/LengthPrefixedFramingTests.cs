using System.Text;
using Xunit;

namespace MonitoringKantor.Browser.Tests;

public sealed class LengthPrefixedFramingTests
{
    [Fact]
    public async Task Frame_RoundTrip_PadaStreamTerfragmentasi()
    {
        var payload = Encoding.UTF8.GetBytes("URL dengan karakter unicode: é 日本語");
        using var stream = new MemoryStream();
        await LengthPrefixedFraming.WriteAsync(stream, payload);
        stream.Position = 0;
        using var throttled = new ThrottledReadStream(stream.ToArray(), 1);
        var restored = await LengthPrefixedFraming.ReadAsync(throttled);
        Assert.NotNull(restored);
        Assert.Equal(payload, restored.Value.ToArray());
        Assert.Null(await LengthPrefixedFraming.ReadAsync(throttled));
    }

    [Fact]
    public async Task Reader_MembacaBeberapaFrameBerurutan()
    {
        using var stream = new MemoryStream();
        await LengthPrefixedFraming.WriteAsync(stream, new byte[] { 1, 2 });
        await LengthPrefixedFraming.WriteAsync(stream, new byte[] { 3, 4, 5 });
        stream.Position = 0;
        Assert.Equal(new byte[] { 1, 2 }, (await LengthPrefixedFraming.ReadAsync(stream))!.Value.ToArray());
        Assert.Equal(new byte[] { 3, 4, 5 }, (await LengthPrefixedFraming.ReadAsync(stream))!.Value.ToArray());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(BrowserProtocol.MaxMessageBytes + 1)]
    public async Task Reader_MenolakPanjangDiLuarBatas(int length)
    {
        using var stream = new MemoryStream(BitConverter.GetBytes(length));
        await Assert.ThrowsAsync<BrowserProtocolException>(async () => await LengthPrefixedFraming.ReadAsync(stream));
    }

    [Fact]
    public async Task Reader_MenolakEofDiTengahPayload()
    {
        using var stream = new MemoryStream([5, 0, 0, 0, 1, 2]);
        await Assert.ThrowsAsync<EndOfStreamException>(async () => await LengthPrefixedFraming.ReadAsync(stream));
    }

    [Fact]
    public async Task Reader_MenghormatiCancellation()
    {
        using var stream = new MemoryStream([5, 0, 0, 0, 1]);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await LengthPrefixedFraming.ReadAsync(stream, cts.Token));
    }

    private sealed class ThrottledReadStream(byte[] data, int maxRead) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, maxRead)], cancellationToken);
    }
}
