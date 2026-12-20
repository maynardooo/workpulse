using System.IO.Pipelines;
using System.Threading.Channels;

namespace MonitoringKantor.Service.IPC.Fakes;

/// <summary>
/// Fake server pipe untuk pengujian unit/integrasi Service tanpa pipe Windows sunguhan.
/// </summary>
public sealed class FakePipeServer : IPipeServer
{
    public string PipeName { get; }
    private readonly Channel<Stream> _connections = Channel.CreateUnbounded<Stream>();
    private readonly CancellationTokenSource _cts = new();
    private bool _disposed;
    public int ReceivedCount { get; private set; }
    private readonly HashSet<string> _activeSessions = new();

    public FakePipeServer(string pipeName)
    {
        PipeName = pipeName ?? throw new ArgumentNullException(nameof(pipeName));
    }

    /// <summary>
    /// Mensimulasikan koneksi klien baru dengan menyediakan <see cref="Stream"/>.
    /// </summary>
    public void SimulateClientConnected(Stream stream)
    {
        _connections.Writer.TryWrite(stream);
    }

    public Task RunAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        _ = Task.Run(async () =>
        {
            try
            {
                await foreach (var stream in _connections.Reader.ReadAllAsync(_cts.Token).ConfigureAwait(false))
                {
                    ReceivedCount++;
                    await stream.DisposeAsync().ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested) { }
        }, CancellationToken.None);

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public void EnsurePipeForSession(string sessionId, string userSid)
    {
        if (!_activeSessions.Contains(sessionId))
            _activeSessions.Add(sessionId);
    }

    /// <inheritdoc />
    public void RemovePipeForSession(string sessionId)
    {
        _activeSessions.Remove(sessionId);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        _connections.Writer.TryComplete();
        _cts.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}
