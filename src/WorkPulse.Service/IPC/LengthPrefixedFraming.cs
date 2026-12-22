using System.Buffers.Binary;
using System.IO;
using System.Threading;

namespace WorkPulse.Service.IPC;

/// <summary>
/// Framing length-prefixed 4 byte little-endian untuk Named Pipe.
/// Maksimal 1 MiB per pesan.
/// </summary>
public static class LengthPrefixedFraming
{
    private const int MaxMessageSize = 1024 * 1024; // 1 MiB

    public static async Task<byte[]?> ReadAsync(Stream stream, CancellationToken cancellationToken)
    {
        var lengthBuffer = new byte[4];
        var totalRead = 0;
        while (totalRead < 4)
        {
            var read = await stream.ReadAsync(lengthBuffer.AsMemory(totalRead, 4 - totalRead), cancellationToken).ConfigureAwait(false);
            if (read == 0) return null; // EOF
            totalRead += read;
        }

        var length = BinaryPrimitives.ReadInt32LittleEndian(lengthBuffer);
        if (length <= 0 || length > MaxMessageSize)
            throw new InvalidDataException($"Panjang pesan tidak valid: {length}.");

        var payload = new byte[length];
        totalRead = 0;
        while (totalRead < length)
        {
            var read = await stream.ReadAsync(payload.AsMemory(totalRead, length - totalRead), cancellationToken).ConfigureAwait(false);
            if (read == 0) throw new EndOfStreamException("EOF saat membaca payload pesan.");
            totalRead += read;
        }

        return payload;
    }

    public static async Task WriteAsync(Stream stream, byte[] payload, CancellationToken cancellationToken)
    {
        if (payload == null) throw new ArgumentNullException(nameof(payload));
        if (payload.Length > MaxMessageSize)
            throw new InvalidDataException($"Pesan terlalu besar: {payload.Length} bytes (maks {MaxMessageSize}).");

        var lengthBuffer = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(lengthBuffer, payload.Length);

        await stream.WriteAsync(lengthBuffer, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}