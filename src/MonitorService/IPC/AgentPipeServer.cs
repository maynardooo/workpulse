using System.IO.Pipes;
using System.Collections.Concurrent;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MonitoringKantor.Service.Configuration;
using System.IO;

namespace MonitoringKantor.Service.IPC;

[SupportedOSPlatform("windows")]
public sealed class AgentPipeServer : IDisposable, IAsyncDisposable
{
    public string PipeName { get; }
    private readonly IOptions<ServiceOptions> _options;
    private readonly ILogger<AgentPipeServer> _logger;
    private readonly Func<Stream, CancellationToken, Task> _handler;
    private readonly ConcurrentDictionary<string, NamedPipeServerStream> _streams = new();
    private readonly CancellationTokenSource _cts = new();
    private bool _disposed;

    public AgentPipeServer(string pipeName, IOptions<ServiceOptions> options, ILogger<AgentPipeServer> logger, Func<Stream, CancellationToken, Task> handler)
    {
        PipeName = string.IsNullOrWhiteSpace(pipeName) ? throw new ArgumentException("Nama pipe wajib diisi.", nameof(pipeName)) : pipeName;
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
    }

    private int _started;

    public Task RunAsync(CancellationToken cancellationToken = default)
    {
        // Idempotent: jangan start accept-loop dua kali untuk pipe yang sama.
        if (System.Threading.Interlocked.Exchange(ref _started, 1) == 1)
            return Task.CompletedTask;
        _logger.LogInformation("AgentPipeServer mulai mendengarkan pipe={PipeName}", PipeName);
        _ = Task.Run(() => AcceptLoopAsync(_cts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var stream = new NamedPipeServerStream(PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.WriteThrough, 0, 0);
                try
                {
                    await stream.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    await stream.DisposeAsync().ConfigureAwait(false);
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Gagal menerima koneksi pipe {PipeName}", PipeName);
                    await stream.DisposeAsync().ConfigureAwait(false);
                    continue;
                }

                _ = Task.Run(() => HandleClientAsync(stream, cancellationToken), CancellationToken.None);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "AgentPipeServer berhenti: {PipeName}", PipeName);
        }
        finally
        {
            foreach (var s in _streams.Values) await s.DisposeAsync().ConfigureAwait(false);
            _streams.Clear();
        }
    }

    private async Task HandleClientAsync(NamedPipeServerStream stream, CancellationToken cancellationToken)
    {
        await using (stream.ConfigureAwait(false))
        {
            try
            {
                await _handler(stream, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Client pipe {PipeName} berhenti: {Message}", PipeName, ex.Message);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        _cts.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}
