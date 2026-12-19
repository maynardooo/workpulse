using MonitoringKantor.Service.Session;

namespace MonitoringKantor.Service.Agent;

/// <summary>
/// Informasi proses Agent yang diluncurkan.
/// </summary>
public sealed record AgentProcessInfo
{
    /// <summary>
    /// Process ID.
    /// </summary>
    public required int ProcessId { get; init; }

    /// <summary>
    /// Session ID pengguna.
    /// </summary>
    public required int SessionId { get; init; }

    /// <summary>
    /// SID pengguna.
    /// </summary>
    public required string UserSid { get; init; }

    /// <summary>
    /// Waktu proses dimulai (UTC).
    /// </summary>
    public required DateTime StartTime { get; init; }

    /// <summary>
    /// Jumlah restart yang sudah dilakukan untuk sesi ini.
    /// </summary>
    public int RestartCount { get; init; }

    /// <summary>
    /// Waktu restart terakhir (UTC), atau DateTime.MinValue jika belum pernah restart.
    /// </summary>
    public DateTime LastRestartTime { get; init; }

    /// <summary>
    /// Handle proses (untuk WaitForExit, TerminateProcess, dll). Caller wajib CloseHandle.
    /// </summary>
    public nint ProcessHandle { get; init; }

    /// <summary>
    /// Apakah proses sudah keluar (HasExited).
    /// </summary>
    public bool HasExited { get; set; }

    /// <summary>
    /// Exit code proses (valid jika HasExited=true).
    /// </summary>
    public int ExitCode { get; set; }

    /// <summary>
    /// Membuat AgentProcessInfo baru.
    /// </summary>
    public static AgentProcessInfo Create(int processId, int sessionId, string userSid, nint processHandle)
    {
        return new AgentProcessInfo
        {
            ProcessId = processId,
            SessionId = sessionId,
            UserSid = userSid,
            StartTime = DateTime.UtcNow,
            RestartCount = 0,
            LastRestartTime = DateTime.MinValue,
            ProcessHandle = processHandle,
            HasExited = false,
            ExitCode = 0
        };
    }

    /// <summary>
    /// Membuat AgentProcessInfo untuk restart (menambah restart count).
    /// </summary>
    public AgentProcessInfo WithRestart(int newProcessId, nint newProcessHandle)
    {
        return this with
        {
            ProcessId = newProcessId,
            ProcessHandle = newProcessHandle,
            RestartCount = RestartCount + 1,
            LastRestartTime = DateTime.UtcNow,
            HasExited = false,
            ExitCode = 0
        };
    }
}

/// <summary>
/// Interface untuk meluncurkan proses MonitorAgent di sesi pengguna via CreateProcessAsUser.
/// </summary>
public interface IAgentLauncher
{
    /// <summary>
    /// Meluncurkan MonitorAgent di sesi pengguna yang diberikan.
    /// </summary>
    /// <param name="sessionInfo">Informasi sesi target (harus memiliki UserToken valid).</param>
    /// <param name="cancellationToken">Token pembatalan.</param>
    /// <returns>AgentProcessInfo berisi PID, handle, dll.</returns>
    /// <exception cref="ArgumentException">Jika sessionInfo tidak valid (UserToken = 0).</exception>
    /// <exception cref="InvalidOperationException">Jika CreateProcessAsUser gagal (Win32 error).</exception>
    Task<AgentProcessInfo> LaunchAgentAsync(SessionInfo sessionInfo, CancellationToken cancellationToken = default);

    /// <summary>
    /// Menghentikan proses Agent dengan graceful (CTRL_SHUTDOWN_EVENT), lalu force terminate jika perlu.
    /// </summary>
    /// <param name="processInfo">Info proses Agent.</param>
    /// <param name="cancellationToken">Token pembatalan.</param>
    /// <returns>True jika berhenti graceful, false jika di-terminate paksa.</returns>
    Task<bool> StopAgentAsync(AgentProcessInfo processInfo, CancellationToken cancellationToken = default);

    /// <summary>
    /// Memeriksa apakah proses Agent masih hidup.
    /// </summary>
    /// <param name="processInfo">Info proses Agent.</param>
    /// <returns>True jika proses masih berjalan.</returns>
    bool IsProcessAlive(AgentProcessInfo processInfo);
}