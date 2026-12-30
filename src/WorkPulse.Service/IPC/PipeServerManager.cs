using System.Collections.Concurrent;
using System.Security.Principal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WorkPulse.Service.Agent;
using WorkPulse.Service.Configuration;
using System.Runtime.Versioning;

namespace WorkPulse.Service.IPC;

[SupportedOSPlatform("windows")]
public sealed class PipeServerManager : IPipeServer
{
    private readonly IOptions<ServiceOptions> _options;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<PipeServerManager> _logger;
    private readonly IStateTransitionHandler _handler;
    private readonly MonotonicSequenceValidator _validator;
    private readonly IAgentHeartbeatNotifier _heartbeatNotifier;
    private readonly ConcurrentDictionary<string, AgentPipeServer> _servers = new();
    private bool _disposed;

    public string PipeName => "WorkPulse.Agent.<SID>";

    public PipeServerManager(
        IOptions<ServiceOptions> options,
        ILoggerFactory loggerFactory,
        IStateTransitionHandler handler,
        MonotonicSequenceValidator validator,
        IAgentWatchdog watchdog)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));
        _logger = loggerFactory.CreateLogger<PipeServerManager>();
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
        _validator = validator ?? throw new ArgumentNullException(nameof(validator));
        ArgumentNullException.ThrowIfNull(watchdog);
        // H-C1: notifier ASLI yang meneruskan heartbeat ke watchdog — sebelumnya
        // handler memakai NullAgentHeartbeatNotifier karena SetHeartbeatNotifier
        // tidak pernah dipanggil, sehingga IsHeartbeatTimeout() selalu false.
        _heartbeatNotifier = new AgentHeartbeatNotifier(
            watchdog, loggerFactory.CreateLogger<AgentHeartbeatNotifier>());
    }

    public void EnsurePipeForSession(string sessionId, string userSid)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            throw new ArgumentException("Session ID wajib diisi.", nameof(sessionId));
        if (string.IsNullOrWhiteSpace(userSid))
            throw new ArgumentException("User SID wajib diisi.", nameof(userSid));
        if (_disposed) throw new ObjectDisposedException(nameof(PipeServerManager));

        if (!IsValidUserSid(userSid))
        {
            _logger.LogWarning("SID user tidak valid untuk SessionId={SessionId} UserSid={UserSid}; pembuatan pipe ditunda sampai SID valid.", sessionId, userSid);
            return;
        }

        var server = CreatePipeServer(sessionId, userSid);
        if (_servers.TryAdd(sessionId, server))
        {
            _ = server.RunAsync();
        }
        _logger.LogInformation("Pipe dipastikan untuk SessionId={SessionId} UserSid={UserSid} (PipeName=WorkPulse.Agent.{SessionId})", sessionId, userSid, sessionId);
    }

    public static bool IsValidUserSid(string userSid)
    {
        if (string.IsNullOrWhiteSpace(userSid)) return false;
        if (userSid.StartsWith("UNKNOWN-", StringComparison.OrdinalIgnoreCase)) return false;
        if (!OperatingSystem.IsWindows())
        {
            // H-T2: di luar Windows (tes di viculus) SecurityIdentifier tidak
            // tersedia — konstruktornya melempar PlatformNotSupportedException
            // sehingga SID valid pun selalu "tidak valid" dan jalur launch
            // WorkPulseWorker tidak pernah jalan di Linux. Validasi struktural
            // format SID (S-1-...) saja. Perilaku di Windows tidak berubah.
            return IsWellFormedSidString(userSid);
        }
        try { _ = new SecurityIdentifier(userSid); return true; }
        catch { return false; }
    }

    /// <summary>
    /// Validasi struktural format SID (S-1-{authority}-{subauthority}...,
    /// semua komponen desimal). Data murni tanpa API Windows agar bisa diuji
    /// di Linux; di Windows <see cref="IsValidUserSid"/> memakai
    /// <see cref="SecurityIdentifier"/> dan metode ini tidak dipakai.
    /// </summary>
    internal static bool IsWellFormedSidString(string userSid)
    {
        if (string.IsNullOrWhiteSpace(userSid)) return false;
        if (!userSid.StartsWith("S-1-", StringComparison.Ordinal)) return false;
        var parts = userSid.Split('-');
        if (parts.Length < 4) return false;
        for (var i = 1; i < parts.Length; i++)
        {
            var part = parts[i];
            if (part.Length == 0) return false;
            foreach (var c in part)
            {
                if (c is < '0' or > '9') return false;
            }
        }
        return true;
    }

    public void RemovePipeForSession(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            throw new ArgumentException("Session ID wajib diisi.", nameof(sessionId));

        if (_servers.TryRemove(sessionId, out var server))
        {
            try { server.Dispose(); }
            catch (Exception ex) { _logger.LogWarning(ex, "Gagal membuang pipe untuk SessionId={SessionId}", sessionId); }
            _logger.LogInformation("Pipe dihapus untuk SessionId={SessionId}", sessionId);
        }
    }

    public Task RunAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(PipeServerManager));
        foreach (var server in _servers.Values)
        {
            server.RunAsync(cancellationToken);
        }
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var (sessionId, server) in _servers)
        {
            try { server.Dispose(); }
            catch (Exception ex) { _logger.LogWarning(ex, "Gagal membuang pipe untuk SessionId={SessionId} saat Dispose", sessionId); }
        }
        _servers.Clear();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Membuat handler koneksi Agen dengan notifier heartbeat ASLI terpasang.
    /// Internal agar wiring produksi ini bisa diuji langsung dari
    /// WorkPulse.Service.Tests (InternalsVisibleTo sudah ada di csproj):
    /// handler yang dibuat di sini harus meneruskan heartbeat ke watchdog,
    /// bukan ke NullAgentHeartbeatNotifier.
    /// </summary>
    internal AgentConnectionHandler CreateConnectionHandler()
    {
        var handlerLogger = _loggerFactory.CreateLogger<AgentConnectionHandler>();
        var handler = new AgentConnectionHandler(_handler, handlerLogger, _validator);
        handler.SetHeartbeatNotifier(_heartbeatNotifier);
        return handler;
    }

    private AgentPipeServer CreatePipeServer(string sessionId, string userSid)
    {
        var pipeName = $"WorkPulse.Agent.{sessionId}";
        var pipeLogger = _loggerFactory.CreateLogger<AgentPipeServer>();
        var handler = CreateConnectionHandler();
        return new AgentPipeServer(
            pipeName, _options, pipeLogger, userSid,
            async (stream, ct) => await handler.RunAsync(stream, sessionId, ct).ConfigureAwait(false));
    }
}