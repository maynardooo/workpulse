using System.Buffers.Binary;

namespace MonitoringKantor.Browser;

public static class LengthPrefixedFraming
{
    public static async ValueTask WriteAsync(Stream stream, ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (payload.IsEmpty || payload.Length > BrowserProtocol.MaxMessageBytes)
            throw new BrowserProtocolException("invalid_message", $"Ukuran payload harus 1-{BrowserProtocol.MaxMessageBytes} byte.");
        var header = new byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)payload.Length);
        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async ValueTask<ReadOnlyMemory<byte>?> ReadAsync(Stream stream,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var header = new byte[sizeof(uint)];
        var first = await stream.ReadAsync(header.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
        if (first == 0) return null;
        await FillAsync(stream, header.AsMemory(1), "header frame", cancellationToken).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (length == 0 || length > BrowserProtocol.MaxMessageBytes)
            throw new BrowserProtocolException("invalid_message", $"Panjang frame {length} byte di luar batas.");
        var payload = new byte[length];
        await FillAsync(stream, payload, "payload frame", cancellationToken).ConfigureAwait(false);
        return payload;
    }

    private static async ValueTask FillAsync(Stream stream, Memory<byte> buffer, string context,
        CancellationToken cancellationToken)
    {
        var readTotal = 0;
        while (readTotal < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer[readTotal..], cancellationToken).ConfigureAwait(false);
            if (read == 0) throw new EndOfStreamException($"EOF di tengah {context}: {readTotal}/{buffer.Length} byte diterima.");
            readTotal += read;
        }
    }
}
