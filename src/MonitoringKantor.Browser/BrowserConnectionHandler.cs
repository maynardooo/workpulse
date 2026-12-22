namespace MonitoringKantor.Browser;

public sealed class BrowserConnectionHandler(BrowserStateCache cache, Action<string>? log = null)
{
    private readonly BrowserStateCache _cache = cache ?? throw new ArgumentNullException(nameof(cache));
    private readonly Action<string>? _log = log;

    public async Task RunAsync(Stream connection, string clientId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (string.IsNullOrWhiteSpace(clientId)) throw new ArgumentException("clientId wajib diisi.", nameof(clientId));
        while (true)
        {
            var frame = await LengthPrefixedFraming.ReadAsync(connection, cancellationToken).ConfigureAwait(false);
            if (frame is null) return;
            BrowserAck ack;
            try
            {
                var snapshot = BrowserProtocolSerializer.DeserializeSnapshot(frame.Value.Span);
                var applied = _cache.Apply(snapshot);
                ack = new BrowserAck
                {
                    SessionId = snapshot.SessionId,
                    Sequence = snapshot.Sequence,
                    Accepted = true,
                    ErrorCode = applied ? null : "duplicate_ignored"
                };
            }
            catch (BrowserProtocolException ex)
            {
                _log?.Invoke($"Pesan browser ditolak untuk client '{clientId}': {ex.Code}.");
                ack = new BrowserAck
                {
                    SessionId = "unknown",
                    Sequence = 0,
                    Accepted = false,
                    ErrorCode = ex.Code
                };
            }
            await LengthPrefixedFraming.WriteAsync(connection,
                BrowserProtocolSerializer.SerializeAck(ack), cancellationToken).ConfigureAwait(false);
        }
    }
}

public sealed class LatestFrameBuffer
{
    private readonly SemaphoreSlim _available = new(0, 1);
    private readonly object _sync = new();
    private ReadOnlyMemory<byte> _latest;

    public void Set(ReadOnlyMemory<byte> frame)
    {
        if (frame.IsEmpty || frame.Length > BrowserProtocol.MaxMessageBytes)
            throw new BrowserProtocolException("invalid_message", "Frame terbaru kosong atau melewati batas.");
        lock (_sync)
        {
            _latest = frame;
            if (_available.CurrentCount == 0) _available.Release();
        }
    }

    public async ValueTask<ReadOnlyMemory<byte>> TakeAsync(CancellationToken cancellationToken)
    {
        await _available.WaitAsync(cancellationToken).ConfigureAwait(false);
        lock (_sync)
        {
            var result = _latest;
            _latest = default;
            return result;
        }
    }
}

public static class BrowserPipeNames
{
    public static string ForUserSid(string userSid)
    {
        if (string.IsNullOrWhiteSpace(userSid) || userSid.Length > 184 ||
            !userSid.All(c => char.IsAsciiLetterOrDigit(c) || c is '-'))
            throw new ArgumentException("SID pengguna tidak valid untuk nama pipe.", nameof(userSid));
        return $"MonitoringKantor.Browser.{userSid}";
    }
}
