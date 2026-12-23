using System.IO.Pipes;
#if WINDOWS
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
#endif
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WorkPulse.Service.Configuration;
using System.IO;

namespace WorkPulse.Service.IPC;

[SupportedOSPlatform("windows")]
public sealed class AgentPipeServer : IDisposable, IAsyncDisposable
{
    public string PipeName { get; }
    private readonly IOptions<ServiceOptions> _options;
    private readonly ILogger<AgentPipeServer> _logger;
    private readonly Func<Stream, CancellationToken, Task> _handler;
    private readonly string _userSid;
    private readonly CancellationTokenSource _cts = new();
    private bool _disposed;

    /// <summary>Jeda sebelum mencoba lagi membuat pipe setelah CreatePipeWithAcl gagal.</summary>
    private static readonly TimeSpan PipeCreateRetryDelay = TimeSpan.FromSeconds(5);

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
        if (System.Threading.Interlocked.Exchange(ref _started, 1) == 1)
            return Task.CompletedTask;
        _logger.LogInformation("AgentPipeServer mulai mendengarkan pipe={PipeName} untuk user SID={UserSid}", PipeName, _userSid);
        _ = Task.Run(() => AcceptLoopAsync(_cts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
#if WINDOWS
                NamedPipeServerStream stream;
                try { stream = CreatePipeWithAcl(PipeName, _userSid); }
                catch (Exception ex)
                {
                    // Fail closed: JANGAN pernah membuat pipe dengan ACL default.
                    // Pipe tanpa ACL yang benar bisa dihubungi proses lain dan dipakai
                    // menyuntikkan transisi palsu. Coba lagi setelah jeda; loop ini
                    // terus mencoba sampai berhasil atau Service berhenti.
                    _logger.LogError(ex, "Gagal membuat pipe dengan ACL {PipeName}; pipe TIDAK dibuat (tanpa fallback ACL default). Coba lagi dalam 5 detik.", PipeName);
                    try { await Task.Delay(PipeCreateRetryDelay, cancellationToken).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
                    continue;
                }
#else
                var stream = new NamedPipeServerStream(PipeName, PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.WriteThrough,
                    0, 0);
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
    private const uint PIPE_ACCESS_DUPLEX = 0x00000003;
    private const uint FILE_FLAG_OVERLAPPED = 0x40000000;
    private const uint PIPE_TYPE_BYTE = 0x00000000;
    private const uint PIPE_READMODE_BYTE = 0x00000000;
    private const uint PIPE_WAIT = 0x00000000;

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES
    {
        public uint nLength;
        public IntPtr lpSecurityDescriptor;
        public bool bInheritHandle;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern Microsoft.Win32.SafeHandles.SafePipeHandle CreateNamedPipe(
        string lpName, uint dwOpenMode, uint dwPipeMode, uint nMaxInstances,
        uint nOutBufferSize, uint nInBufferSize, uint nDefaultTimeOut,
        ref SECURITY_ATTRIBUTES lpSecurityAttributes);

    private static NamedPipeServerStream CreatePipeWithAcl(string pipeName, string userSid)
    {
        var dacl = new DiscretionaryAcl(false, false, 3);
        dacl.AddAccess(AccessControlType.Allow,
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            (int)PipeAccessRights.FullControl, InheritanceFlags.None, PropagationFlags.None);
        dacl.AddAccess(AccessControlType.Allow,
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            (int)PipeAccessRights.FullControl, InheritanceFlags.None, PropagationFlags.None);
        dacl.AddAccess(AccessControlType.Allow,
            new SecurityIdentifier(userSid),
            (int)(PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize), InheritanceFlags.None, PropagationFlags.None);

        var sd = new CommonSecurityDescriptor(false, false, ControlFlags.None, null, null, null, dacl);
        var sdBytes = new byte[sd.BinaryLength];
        sd.GetBinaryForm(sdBytes, 0);
        var sdHandle = GCHandle.Alloc(sdBytes, GCHandleType.Pinned);
        try
        {
            var sa = new SECURITY_ATTRIBUTES
            {
                nLength = (uint)Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
                lpSecurityDescriptor = sdHandle.AddrOfPinnedObject(),
                bInheritHandle = false
            };
            var handle = CreateNamedPipe("\\\\.\\pipe\\" + pipeName,
                PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED,
                PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT,
                255,
                0, 0, 0, ref sa);
            if (handle == null || handle.IsInvalid)
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "CreateNamedPipe gagal");
            return new NamedPipeServerStream(PipeDirection.InOut, true, false, handle);
        }
        finally
        {
            sdHandle.Free();
        }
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