using System.IO.Pipes;
using System.Collections.Concurrent;
#if WINDOWS
using System.Runtime.InteropServices;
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
                // SetAccessControl TIDAK BISA dipakai: handle NamedPipeServerStream
                // tidak dibuka dengan WRITE_DAC, sehingga SetSecurityInfo selalu
                // UnauthorizedAccessException dan membunuh accept-loop (pipe hilang).
                // ACL dipasang via SetNamedSecurityInfo berdasarkan NAMA pipe.
                // Kegagalan di sini tidak boleh membunuh pipe server: pipe tetap
                // dibuat (ACL default), kegagalan hanya di-log sebagai warning.
                try { ApplyPipeAcl(PipeName, _userSid); }
                catch (Exception ex) { _logger.LogWarning(ex, "Gagal memasang ACL pipe {PipeName}; memakai ACL default", PipeName); }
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
    // P/Invoke untuk memasang ACL pipe berdasarkan nama (SetNamedSecurityInfo).
    // Dipakai karena SetAccessControl gagal: handle NamedPipeServerStream tidak
    // punya WRITE_DAC. SetNamedSecurityInfo bekerja pada nama pipe dan tidak
    // butuh handle, sehingga tidak mentok "All pipe instances are busy" seperti icacls.
    private const uint DACL_SECURITY_INFORMATION = 0x00000004;
    private const int SE_KERNEL_OBJECT = 6;

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint SetNamedSecurityInfo(
        string pObjectName, int ObjectType, uint SecurityInfo,
        IntPtr psidOwner, IntPtr psidGroup, IntPtr pSacl, IntPtr pDacl);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetSecurityDescriptorDacl(
        IntPtr pSecurityDescriptor, out bool lpbDaclPresent,
        out IntPtr pDacl, out bool lpbDaclDefaulted);

    /// <summary>
    /// ACL eksplisit untuk pipe: LocalSystem + Administrators FullControl,
    /// user sesi (SID) ReadWrite. Tanpa ini, pipe memakai ACL default yang
    /// menolak user sesi sehingga Agent selalu "Access to the path is denied".
    /// DACL dibangun via PipeSecurity (managed), lalu dipasang ke pipe dengan
    /// SetNamedSecurityInfo berdasarkan nama pipe.
    /// </summary>
    private static void ApplyPipeAcl(string pipeName, string userSid)
    {
        var ps = new PipeSecurity();
        ps.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        ps.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        ps.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(userSid),
            PipeAccessRights.ReadWrite, AccessControlType.Allow));

        var sd = new byte[4096];
        ps.GetSecurityDescriptorBinaryForm(sd, 0, AccessControlSections.Access);
        var handle = GCHandle.Alloc(sd, GCHandleType.Pinned);
        try
        {
            var sdPtr = handle.AddrOfPinnedObject();
            if (!GetSecurityDescriptorDacl(sdPtr, out var present, out var dacl, out _))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "GetSecurityDescriptorDacl gagal");
            if (!present || dacl == IntPtr.Zero)
                throw new InvalidOperationException("DACL tidak ada di security descriptor");
            var rc = SetNamedSecurityInfo("\\\\.\\pipe\\" + pipeName, SE_KERNEL_OBJECT,
                DACL_SECURITY_INFORMATION, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, dacl);
            if (rc != 0)
                throw new System.ComponentModel.Win32Exception((int)rc, "SetNamedSecurityInfo gagal");
        }
        finally
        {
            handle.Free();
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
