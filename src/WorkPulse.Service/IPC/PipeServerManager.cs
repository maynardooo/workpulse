using System.Collections.Concurrent;
using System.Security.Principal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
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
    private readonly ConcurrentDictionary<string, AgentPipeServer> _servers = new();
    private bool _disposed;

    public string PipeName => "WorkPulse.Agent.<SID>";

    public PipeServerManager(
        IOptions<ServiceOptions> options,
        ILoggerFactory loggerFactory,
        IStateTransitionHandler handler,
        MonotonicSequenceValidator validator)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));
        _logger = loggerFactory.CreateLogger<PipeServerManager>();
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
        _validator = validator ?? throw new ArgumentNullException(nameof(validator));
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
        try { _ = new SecurityIdentifier(userSid); return true; }
        catch { return false; }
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

    private AgentPipeServer CreatePipeServer(string sessionId, string userSid)
    {
        var pipeName = $"WorkPulse.Agent.{sessionId}";
        var handlerLogger = _loggerFactory.CreateLogger<AgentConnectionHandler>();
        var pipeLogger = _loggerFactory.CreateLogger<AgentPipeServer>();
        var handler = new AgentConnectionHandler(_handler, handlerLogger, _validator);
        return new AgentPipeServer(
            pipeName, _options, pipeLogger, userSid,
            async (stream, ct) => await handler.RunAsync(stream, sessionId, ct).ConfigureAwait(false));
    }
}