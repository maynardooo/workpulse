using System.IO.Pipes;
using System.Text.Json;
using MonitoringKantor.Browser;

namespace MonitoringKantor.NativeHost;

public sealed class NativeHostRelay(Stream browserInput, Stream browserOutput, string pipeName, Action<string>? log = null)
{
    private readonly Stream _browserInput = browserInput ?? throw new ArgumentNullException(nameof(browserInput));
    private readonly Stream _browserOutput = browserOutput ?? throw new ArgumentNullException(nameof(browserOutput));
    private readonly string _pipeName = string.IsNullOrWhiteSpace(pipeName) ? throw new ArgumentException("Nama pipe wajib diisi.", nameof(pipeName)) : pipeName;
    private readonly Action<string>? _log = log;
    private readonly LatestFrameBuffer _latest = new();
    private readonly SemaphoreSlim _outputLock = new(1, 1);
    private readonly string _hostId = Guid.NewGuid().ToString("N");

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var browserTask = ReadBrowserAsync(cts.Token);
        var agentTask = RunAgentLoopAsync(cts.Token);
        var pingTask = PingLoopAsync(cts.Token);
        var completed = await Task.WhenAny(browserTask, agentTask, pingTask).ConfigureAwait(false);
        cts.Cancel();
        try { await Task.WhenAll(browserTask, agentTask, pingTask).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        if (completed.IsFaulted) await completed.ConfigureAwait(false);
    }

    private async Task ReadBrowserAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var frame = await LengthPrefixedFraming.ReadAsync(_browserInput, cancellationToken).ConfigureAwait(false);
            if (frame is null) return;
            try
            {
                _ = BrowserProtocolSerializer.DeserializeSnapshot(frame.Value.Span);
                _latest.Set(frame.Value);
            }
            catch (BrowserProtocolException ex)
            {
                _log?.Invoke($"Pesan ekstensi ditolak: {ex.Code}.");
                await WriteOutputAsync(BrowserProtocolSerializer.SerializeAck(new BrowserAck
                {
                    SessionId = "unknown",
                    Sequence = 0,
                    Accepted = false,
                    ErrorCode = ex.Code
                }), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task RunAgentLoopAsync(CancellationToken cancellationToken)
    {
        var delaySeconds = 1;
        while (true)
        {
            try
            {
                using var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                await pipe.ConnectAsync(2000, cancellationToken).ConfigureAwait(false);
                delaySeconds = 1;
                await RunConnectedAsync(pipe, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException or ObjectDisposedException)
            {
                _log?.Invoke($"Koneksi Agen belum tersedia; mencoba lagi dalam {delaySeconds} detik ({ex.GetType().Name}).");
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds), cancellationToken).ConfigureAwait(false);
                delaySeconds = Math.Min(delaySeconds * 2, 10);
            }
        }
    }

    private async Task RunConnectedAsync(NamedPipeClientStream pipe, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var writer = ForwardFramesAsync(pipe, cts.Token);
        var reader = ForwardAcksAsync(pipe, cts.Token);
        var completed = await Task.WhenAny(writer, reader).ConfigureAwait(false);
        cts.Cancel();
        try { await Task.WhenAll(writer, reader).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        if (completed.IsFaulted) await completed.ConfigureAwait(false);
        if (completed.IsCompletedSuccessfully && !cts.IsCancellationRequested)
            throw new IOException("Koneksi Agen berakhir.");
    }

    private async Task ForwardFramesAsync(Stream pipe, CancellationToken cancellationToken)
    {
        while (true)
        {
            var frame = await _latest.TakeAsync(cancellationToken).ConfigureAwait(false);
            await LengthPrefixedFraming.WriteAsync(pipe, frame, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ForwardAcksAsync(Stream pipe, CancellationToken cancellationToken)
    {
        while (true)
        {
            var frame = await LengthPrefixedFraming.ReadAsync(pipe, cancellationToken).ConfigureAwait(false);
            if (frame is null) throw new EndOfStreamException("Agen menutup koneksi native host.");
            await WriteOutputAsync(frame.Value, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task PingLoopAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
            var ping = JsonSerializer.SerializeToUtf8Bytes(new { protocol_version = 1, type = "ping", host_id = _hostId });
            await WriteOutputAsync(ping, cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask WriteOutputAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken)
    {
        await _outputLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { await LengthPrefixedFraming.WriteAsync(_browserOutput, frame, cancellationToken).ConfigureAwait(false); }
        finally { _outputLock.Release(); }
    }
}
