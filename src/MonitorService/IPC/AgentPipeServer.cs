using System.IO.Pipes;
using System.Collections.Concurrent;
#if WINDOWS
using System.Security.AccessControl;
using System.Security.Principal;
#endif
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
    private readonly string _userSid;
    private readonly ConcurrentDictionary<string, NamedPipeServerStream> _streams = new();
    private readonly CancellationTokenSource _cts = new();
    private bool _disposed;

    public AgentPipeServer(string pipeName, IOptions<ServiceOptions> options, ILogger<AgentPipeServer> logger, string userSid, Func<Stream, CancellationToken, Task> handler)
    {
        PipeName = string.IsNullOrWhiteSpace(pipeName) ? throw new ArgumentException("Nama pipe wajib diisi.", nameof(pipeName)) : pipeName;
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _userSid = string.IsNullOrWhiteSpace(userSid) ? throw new ArgumentException("User SID wajib diisi.", nameof(userSid)) : userSid;
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
    }

    private int _started;

    public Task RunAsync(CancellationToken cancellationToken = default)
    {
        // Idempotent: jangan start accept-loop dua kali untuk pipe yang sama.
        if (System.Threading.Interlocked.Exchange(ref _started, 1) == 1)
            return Task.CompletedTask;
        _logger.LogInformation("AgentPipeServer mulai mendengarkan pipe={PipeName} untuk user SID={UserSid}", PipeName, _userSid);
        var aclCommand = "icacls \"\\\\.\\pipe\\" + PipeName + "\" /grant \"" + _userSid + ":(R,W)\"";
        _logger.LogWarning("PIPE ACL: Pipe {PipeName} dibuat tanpa ACL eksplisit. Atur ACL manual via: {AclCommand}", PipeName, aclCommand);
        _ = Task.Run(() => AcceptLoopAsync(_cts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var stream = new NamedPipeServerStream(PipeName, PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.WriteThrough,
                    0, 0);
#if WINDOWS
                // .NET 8 tidak punya konstruktor NamedPipeServerStream dengan PipeSecurity
                // (hanya ada di .NET Framework). ACL dipasang via SetAccessControl
                // sebelum WaitForConnectionAsync, agar klien pertama pun sudah diizinkan.
                stream.SetAccessControl(BuildPipeSecurity());
#endif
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

                var clientId = Guid.NewGuid().ToString("N")[..8];
                _logger.LogInformation("Klien pipe terhubung: Pipe={PipeName}, ClientId={ClientId}, UserSid={UserSid}",
                    PipeName, clientId, _userSid);
                _ = Task.Run(() => HandleClientAsync(stream, cancellationToken, clientId), CancellationToken.None);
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

    private async Task HandleClientAsync(NamedPipeServerStream stream, CancellationToken cancellationToken, string clientId)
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
                _logger.LogWarning(ex, "Client pipe {PipeName} ClientId={ClientId} berhenti: {Message}", PipeName, clientId, ex.Message);
            }
        }
    }

#if WINDOWS
    /// <summary>
    /// ACL eksplisit untuk pipe: LocalSystem + Administrators FullControl,
    /// user sesi (SID) ReadWrite. Tanpa ini, pipe memakai ACL default yang
    /// menolak user sesi sehingga Agent selalu "Access to the path is denied".
    /// icacls tidak bisa memperbaiki pipe yang sedang hidup (single-instance
    /// selalu "busy"), jadi ACL harus dipasang di kode saat pipe dibuat.
    /// </summary>
    private PipeSecurity BuildPipeSecurity()
    {
        var ps = new PipeSecurity();
        ps.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        ps.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        ps.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(_userSid),
            PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return ps;
    }
#endif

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
