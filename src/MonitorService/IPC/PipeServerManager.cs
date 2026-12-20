using System.Collections.Concurrent;
using System.Security.Principal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MonitoringKantor.Service.Configuration;
using System.Runtime.Versioning;

namespace MonitoringKantor.Service.IPC;

/// <summary>
/// Mengelola beberapa <see cref="AgentPipeServer"/> — satu per sesi pengguna (per-SID).
/// Setiap pipe menggunakan nama <c>MonitoringKantor.Agent.{SID}</c> sesuai desain Tugas 6.
/// Service adalah singleton, tetapi pipe-nya per sesi: tiap sesi aktif mendapat pipe-nya sendiri.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class PipeServerManager : IPipeServer
{
    private readonly IOptions<ServiceOptions> _options;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<PipeServerManager> _logger;
    private readonly IAgentObservationStore _store;
    private readonly MonotonicSequenceValidator _validator;
    private readonly ConcurrentDictionary<string, AgentPipeServer> _servers = new();
    private bool _disposed;

    public string PipeName => "MonitoringKantor.Agent.<SID>";

    public PipeServerManager(
        IOptions<ServiceOptions> options,
        ILoggerFactory loggerFactory,
        IAgentObservationStore store,
        MonotonicSequenceValidator validator)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));
        _logger = loggerFactory.CreateLogger<PipeServerManager>();
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _validator = validator ?? throw new ArgumentNullException(nameof(validator));
    }

    /// <inheritdoc />
    public void EnsurePipeForSession(string sessionId, string userSid)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            throw new ArgumentException("Session ID wajib diisi.", nameof(sessionId));
        if (string.IsNullOrWhiteSpace(userSid))
            throw new ArgumentException("User SID wajib diisi.", nameof(userSid));
        if (_disposed) throw new ObjectDisposedException(nameof(PipeServerManager));

        // Jangan buat pipe kalau SID user belum diketahui (mis. saat boot sebelum
        // ada user login). Pipe dengan ACL default tidak memberi akses ke user,
        // sehingga Agent akan selalu ACCESS DENIED. Tunda pembuatan pipe sampai
        // SID valid; reconcile loop / session Logon akan memanggil lagi.
        if (!IsValidUserSid(userSid))
        {
            _logger.LogWarning("SID user tidak valid untuk SessionId={SessionId} UserSid={UserSid}; pembuatan pipe ditunda sampai SID valid.", sessionId, userSid);
            return;
        }

        var server = CreatePipeServer(sessionId, userSid);
        if (_servers.TryAdd(sessionId, server))
        {
            // Server baru harus langsung mendengarkan; RunAsync() manager hanya
            // men-start server yang sudah ada saat startup (saat itu _servers masih kosong).
            _ = server.RunAsync();
        }
        _logger.LogInformation("Pipe dipastikan untuk SessionId={SessionId} UserSid={UserSid} (PipeName=MonitoringKantor.Agent.{SessionId})", sessionId, userSid, sessionId);
    }

    /// <summary>
    /// Validasi apakah <paramref name="userSid"/> adalah SID Windows yang valid
    /// (bukan placeholder UNKNOWN yang dihasilkan saat SID belum dapat di-resolve).
    /// </summary>
    public static bool IsValidUserSid(string userSid)
    {
        if (string.IsNullOrWhiteSpace(userSid)) return false;
        if (userSid.StartsWith("UNKNOWN-", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            _ = new SecurityIdentifier(userSid);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <inheritdoc />
    public void RemovePipeForSession(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            throw new ArgumentException("Session ID wajib diisi.", nameof(sessionId));

        if (_servers.TryRemove(sessionId, out var server))
        {
            try
            {
                server.Dispose();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Gagal membuang pipe untuk SessionId={SessionId}", sessionId);
            }
            _logger.LogInformation("Pipe dihapus untuk SessionId={SessionId}", sessionId);
        }
    }

    /// <inheritdoc />
    public Task RunAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(PipeServerManager));

        foreach (var server in _servers.Values)
        {
            server.RunAsync(cancellationToken);
        }
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        foreach (var (sessionId, server) in _servers)
        {
            try
            {
                server.Dispose();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Gagal membuang pipe untuk SessionId={SessionId} saat Dispose", sessionId);
            }
        }
        _servers.Clear();
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    private AgentPipeServer CreatePipeServer(string sessionId, string userSid)
    {
        var pipeName = $"MonitoringKantor.Agent.{sessionId}";
        var handlerLogger = _loggerFactory.CreateLogger<AgentConnectionHandler>();
        var pipeLogger = _loggerFactory.CreateLogger<AgentPipeServer>();
        var handler = new AgentConnectionHandler(_store, handlerLogger, _validator);
        return new AgentPipeServer(
            pipeName,
            _options,
            pipeLogger,
            userSid,
            async (stream, ct) => await handler.RunAsync(stream, sessionId, ct).ConfigureAwait(false));
    }
}