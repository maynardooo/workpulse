using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Serilog;
using WorkPulse.Core.Serialization;

namespace WorkPulse.Agent.Ipc;

/// <summary>
/// Pipe server perintah di sisi Agent (H-C2).
///
/// Service mengirim perintah shutdown ke pipe ini — BUKAN ke pipe
/// <c>WorkPulse.Agent.{SessionId}</c> milik Service sendiri. Percobaan lama
/// justru connect sebagai client ke pipe Service itu, sehingga pesan
/// shutdown jatuh ke <c>default:</c> handler Service → ArgumentException →
/// selalu fallback TerminateProcess.
///
/// Pipe perintah ini dimiliki Agent: <c>WorkPulse.Agent.Cmd.{SessionId}</c>.
/// Saat perintah shutdown yang valid diterima, callback peminta shutdown
/// dipanggil (di Program.cs: membatalkan token loop observasi, jadi Agent
/// keluar normal dengan kode 0) dan dibalas shutdown_ack.
///
/// ACL pipe mengikuti pola Service (AgentPipeServer): tepat 3 ACE Allow —
/// LocalSystem + Administrators FullControl, user sesi ReadWrite+Synchronize
/// — dipasang SAAT pembuatan pipe, karena ACL pipe tidak bisa diubah
/// setelah pipe ada.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class AgentCommandServer : IAsyncDisposable
{
    /// <summary>Nama pipe perintah untuk satu sesi. Satu definisi di sisi Agent.</summary>
    public static string CommandPipeName(int sessionId) => $"WorkPulse.Agent.Cmd.{sessionId}";

    public string PipeName { get; }

    private readonly int _sessionId;
    private readonly Func<Task> _onShutdownRequested;
    private readonly ILogger? _logger;
    private readonly string _userSid;
    private readonly CancellationTokenSource _cts = new();
    private CancellationTokenSource? _linkedCts;
    private int _started;
    private bool _disposed;

    private static readonly JsonSerializerOptions JsonOptions = AgentProtocolJsonOptions.Options;

    public AgentCommandServer(int sessionId, Func<Task> onShutdownRequested, string? userSid = null, ILogger? logger = null)
    {
        _sessionId = sessionId;
        _onShutdownRequested = onShutdownRequested ?? throw new ArgumentNullException(nameof(onShutdownRequested));
        _logger = logger;
        _userSid = userSid ?? ResolveCurrentUserSid();
        PipeName = CommandPipeName(sessionId);
    }

    public Task RunAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _started, 1) == 1)
            return Task.CompletedTask;
        _linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
        _logger?.Information("AgentCommandServer mulai mendengarkan pipe={PipeName}", PipeName);
        _ = Task.Run(() => AcceptLoopAsync(_linkedCts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                NamedPipeServerStream stream;
                try
                {
                    stream = CreatePipeWithAcl(PipeName, _userSid);
                }
                catch (Exception ex)
                {
                    // Fail closed: jangan pernah membuat pipe perintah dengan
                    // ACL default — pipe itu bisa dipakai proses lain untuk
                    // mematikan Agent. Coba lagi setelah jeda.
                    _logger?.Error(ex, "Gagal membuat pipe perintah {PipeName}; pipe TIDAK dibuat (tanpa fallback ACL default). Coba lagi dalam 5 detik.", PipeName);
                    try { await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false); }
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
                    _logger?.Warning(ex, "Gagal menerima koneksi pipe perintah {PipeName}", PipeName);
                    await stream.DisposeAsync().ConfigureAwait(false);
                    continue;
                }

                _logger?.Information("Klien pipe perintah terhubung: Pipe={PipeName}", PipeName);
                _ = Task.Run(() => HandleClientAsync(stream, cancellationToken), CancellationToken.None);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _logger?.Warning(ex, "AgentCommandServer berhenti: {PipeName}", PipeName);
        }
    }

    private async Task HandleClientAsync(NamedPipeServerStream stream, CancellationToken cancellationToken)
    {
        await using (stream.ConfigureAwait(false))
        {
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    var frame = await LengthPrefixedFraming.ReadAsync(stream, cancellationToken).ConfigureAwait(false);
                    if (frame is null)
                        return;

                    var response = await HandleCommandAsync(frame).ConfigureAwait(false);
                    var payload = JsonSerializer.SerializeToUtf8Bytes(response, JsonOptions);
                    // Balasan ditulis dengan CancellationToken.None: bila
                    // callback shutdown sudah membatalkan token luar, balasan
                    // ini tetap harus sampai ke Service.
                    await LengthPrefixedFraming.WriteAsync(stream, payload, CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            catch (Exception ex)
            {
                _logger?.Warning(ex, "Client pipe perintah {PipeName} berhenti: {Message}", PipeName, ex.Message);
            }
        }
    }

    private async Task<CommandResponse> HandleCommandAsync(byte[] frame)
    {
        CommandMessage message;
        try
        {
            message = JsonSerializer.Deserialize<CommandMessage>(frame, JsonOptions)
                ?? throw new ArgumentException("Payload perintah berisi null.");
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            _logger?.Warning(ex, "Perintah pipe tidak valid (JSON rusak).");
            return ErrorResponse("invalid_message", "JSON perintah tidak valid.");
        }

        if (message.ProtocolVersion != 1)
            return ErrorResponse("unsupported_protocol_version", "Versi protokol tidak didukung.");
        if (message.SessionId != _sessionId.ToString())
            return ErrorResponse("session_mismatch", "session_id perintah tidak cocok dengan sesi Agent ini.");

        switch (message.Type)
        {
            case "shutdown":
                _logger?.Information("Perintah shutdown diterima via pipe perintah (session={SessionId}).", _sessionId);
                await _onShutdownRequested().ConfigureAwait(false);
                return new CommandResponse
                {
                    ProtocolVersion = 1,
                    Type = "shutdown_ack",
                    SessionId = _sessionId.ToString(),
                    Accepted = true
                };
            default:
                _logger?.Warning("Tipe perintah tidak didukung: {Type}", message.Type);
                return ErrorResponse("unsupported_message_type", $"Tipe perintah tidak didukung: {message.Type}");
        }
    }

    private CommandResponse ErrorResponse(string errorCode, string errorMessage) => new()
    {
        ProtocolVersion = 1,
        Type = "error",
        SessionId = _sessionId.ToString(),
        Accepted = false,
        ErrorCode = errorCode,
        ErrorMessage = errorMessage
    };

    /// <summary>
    /// Satu entri ACE untuk pipe perintah: SID sebagai string dan hak aksesnya.
    /// Data murni (tanpa API ACL) agar kebijakan keamanan pipe bisa diuji di
    /// Linux — pola yang sama seperti AgentPipeServer di Service.
    /// </summary>
    public sealed record PipeAccessEntry(string Sid, PipeAccessRights Rights);

    /// <summary>
    /// Kebijakan keamanan pipe perintah: tepat 3 ACE Allow — LocalSystem
    /// (S-1-5-18) dan Administrators (S-1-5-32-544) FullControl (Service
    /// jalan sebagai SYSTEM dan harus bisa connect), user sesi
    /// ReadWrite+Synchronize. Tanpa ACE Everyone / Anonymous.
    /// </summary>
    public static IReadOnlyList<PipeAccessEntry> BuildPipeAccessRules(string userSid)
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
    /// Hanya boleh dipanggil di Windows: konstruktor <see cref="PipeSecurity"/>
    /// melempar PlatformNotSupportedException di platform lain.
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

    private static string ResolveCurrentUserSid()
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                return WindowsIdentity.GetCurrent().User?.Value ?? "S-1-5-21-0-0-0-1000";
            }
            catch
            {
                return "S-1-5-21-0-0-0-1000";
            }
        }

        // Di luar Windows SID tidak dipakai (pipe dibuat tanpa ACL eksplisit).
        return "S-1-5-21-0-0-0-1000";
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed)
            return ValueTask.CompletedTask;
        _disposed = true;
        _cts.Cancel();
        _cts.Dispose();
        _linkedCts?.Cancel();
        _linkedCts?.Dispose();
        return ValueTask.CompletedTask;
    }

    private sealed record CommandMessage
    {
        public int ProtocolVersion { get; init; }
        public string Type { get; init; } = string.Empty;
        public string SessionId { get; init; } = string.Empty;
    }

    private sealed record CommandResponse
    {
        public int ProtocolVersion { get; init; }
        public string Type { get; init; } = string.Empty;
        public string SessionId { get; init; } = string.Empty;
        public bool Accepted { get; init; }
        public string? ErrorCode { get; init; }
        public string? ErrorMessage { get; init; }
    }
}
