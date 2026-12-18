using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Runtime.Versioning;
using MonitoringKantor.Browser;

namespace MonitoringKantor.Agent;

[SupportedOSPlatform("windows")]
public sealed class BrowserPipeServer(string pipeName, BrowserStateCache cache, Action<string>? log = null)
{
    private readonly string _pipeName = string.IsNullOrWhiteSpace(pipeName) ? throw new ArgumentException("Nama pipe wajib diisi.", nameof(pipeName)) : pipeName;
    private readonly BrowserStateCache _cache = cache ?? throw new ArgumentNullException(nameof(cache));
    private readonly Action<string>? _log = log;
    private readonly ConcurrentDictionary<int, NamedPipeServerStream> _streams = new();
    private readonly ConcurrentDictionary<int, Task> _clients = new();
    private int _nextId;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                var id = Interlocked.Increment(ref _nextId);
                var stream = CreateStream();
                _streams[id] = stream;
                try { await stream.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false); }
                catch { _streams.TryRemove(id, out _); await stream.DisposeAsync(); throw; }
                var task = HandleClientAsync(id, stream, cancellationToken);
                _clients[id] = task;
                _ = task.ContinueWith(completed =>
                {
                    _clients.TryRemove(id, out var removedClient);
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (IOException ex)
        {
            _log?.Invoke($"Named pipe browser gagal pada tahap accept: {ex.Message}");
            throw new IOException("Named pipe browser gagal menerima koneksi.", ex);
        }
        finally
        {
            foreach (var stream in _streams.Values) await stream.DisposeAsync();
            _streams.Clear();
            try { await Task.WhenAll(_clients.Values).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
            { _log?.Invoke($"Client browser berhenti saat shutdown: {ex.Message}"); }
        }
    }

    private NamedPipeServerStream CreateStream() => new(_pipeName, PipeDirection.InOut,
        NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 0, BrowserProtocol.MaxMessageBytes + sizeof(uint));

    private async Task HandleClientAsync(int id, NamedPipeServerStream stream, CancellationToken cancellationToken)
    {
        await using (stream.ConfigureAwait(false))
        {
            try { await new BrowserConnectionHandler(_cache, _log).RunAsync(stream, $"pipe-{id}", cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            catch (Exception ex) when (ex is IOException or BrowserProtocolException or InvalidOperationException or ObjectDisposedException)
            { _log?.Invoke($"Client browser pipe-{id} berhenti: {ex.GetType().Name}: {ex.Message}"); }
            finally { _streams.TryRemove(id, out _); _clients.TryRemove(id, out _); }
        }
    }
}
