using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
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

    /// <summary>
    /// Satu entri ACE untuk pipe: SID sebagai string dan hak aksesnya.
    /// Data murni (tanpa API ACL) agar kebijakan keamanan pipe bisa diuji di
    /// Linux: <see cref="PipeSecurity"/> sendiri melempar
    /// <see cref="PlatformNotSupportedException"/> di luar Windows, jadi
    /// isi ACL tidak bisa diuji lewat <see cref="BuildPipeSecurity"/> di viculus.
    /// </summary>
    internal sealed record PipeAccessEntry(string Sid, PipeAccessRights Rights);

    /// <summary>
    /// Kebijakan keamanan pipe: tepat 3 ACE Allow — LocalSystem (S-1-5-18) dan
    /// Administrators (S-1-5-32-544) FullControl, user sesi ReadWrite+Synchronize.
    /// Tanpa ACE Everyone (S-1-1-0) / Anonymous (S-1-5-7): itulah isi ACL default
    /// yang membuat pipe menolak Agent di Dell, 24 Des 2026. SID ditulis sebagai
    /// string literal well-known (stabil, tidak berubah) agar metode ini murni
    /// data dan bisa diuji di platform mana pun.
    /// </summary>
    internal static IReadOnlyList<PipeAccessEntry> BuildPipeAccessRules(string userSid)
    {
        return
        [
            new PipeAccessEntry("S-1-5-18", PipeAccessRights.FullControl),
            new PipeAccessEntry("S-1-5-32-544", PipeAccessRights.FullControl),
            new PipeAccessEntry(userSid, PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize),
        ];
    }

    /// <summary>
    /// Membangun deskriptor keamanan pipe dari <see cref="BuildPipeAccessRules"/>.
    /// Internal agar bisa diuji langsung dari WorkPulse.Service.Tests
    /// (InternalsVisibleTo sudah ada di csproj). Hanya boleh dipanggil di Windows:
    /// konstruktor <see cref="PipeSecurity"/> melempar PlatformNotSupportedException
    /// di platform lain.
    /// </summary>
    internal static PipeSecurity BuildPipeSecurity(string userSid)
    {
        var pipeSecurity = new PipeSecurity();
        foreach (var entry in BuildPipeAccessRules(userSid))
        {
            pipeSecurity.AddAccessRule(new PipeAccessRule(
                new SecurityIdentifier(entry.Sid),
                entry.Rights, AccessControlType.Allow));
        }

        return pipeSecurity;
    }

    /// <summary>
    /// Membuat pipe server dengan ACL eksplisit dari <see cref="BuildPipeSecurity"/>.
    /// ACL HARUS dipasang SAAT pembuatan pipe: ACL pipe tidak bisa diubah setelah
    /// pipe ada (SetNamedSecurityInfo gagal Win32 161; SetAccessControl gagal di
    /// .NET 8 karena konstruktor default tidak menyediakan WRITE_DAC).
    ///
    /// Karena itu implementasi ini memakai API .NET (NamedPipeServerStreamAcl.Create)
    /// yang memasang PipeSecurity pada saat pembuatan — BUKAN P/Invoke CreateNamedPipe
    /// di balik direktif prakondisi WINDOWS. Alasannya: simbol WINDOWS hanya didefinisikan bila
    /// properti MSBuild OS adalah Windows_NT. Build di viculus (Linux) tidak
    /// mendefinisikannya meski target -r win-x64, sehingga jalur P/Invoke lama
    /// tidak pernah terkompilasi di build viculus dan pipe selalu dibuat dengan
    /// ACL default (Agent ditolak "Access to the path is denied", Dell 24 Des 2026).
    /// API .NET ini tidak bergantung pada simbol kompilasi maupun host build,
    /// sehingga build viculus dan build Dell menghasilkan pipe yang sama.
    /// Di luar Windows dipakai konstruktor biasa (perilaku lama cabang #else).
    /// </summary>
    private static NamedPipeServerStream CreatePipeWithAcl(string pipeName, string userSid)
    {
        if (OperatingSystem.IsWindows())
        {
            return NamedPipeServerStreamAcl.Create(
                pipeName,
                PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.WriteThrough,
                0, 0,
                BuildPipeSecurity(userSid),
                HandleInheritability.None);
        }

        return new NamedPipeServerStream(pipeName, PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.WriteThrough,
            0, 0);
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