using MonitoringKantor.Service.Configuration;
using MonitoringKantor.Service.Session;

namespace MonitoringKantor.Service.Agent;

/// <summary>
/// Interface untuk mengawasi (watchdog) proses Agent: liveness check, restart dengan backoff.
/// </summary>
public interface IAgentWatchdog
{
    /// <summary>
    /// Mendaftarkan proses Agent untuk diawasi.
    /// </summary>
    /// <param name="processInfo">Info proses Agent.</param>
    /// <param name="sessionInfo">Informasi sesi pengguna.</param>
    /// <param name="launchFunc">Fungsi untuk meluncurkan ulang Agent (dipanggil saat restart).</param>
    /// <param name="cancellationToken">Token pembatalan.</param>
    Task RegisterAsync(
        AgentProcessInfo processInfo,
        SessionInfo sessionInfo,
        Func<SessionInfo, CancellationToken, Task<AgentProcessInfo>> launchFunc,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Membatalkan pengawasan untuk proses Agent (mis. user logoff, service stop).
    /// </summary>
    /// <param name="processId">Process ID Agent.</param>
    /// <param name="cancellationToken">Token pembatalan.</param>
    Task UnregisterAsync(int processId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Memeriksa liveness semua Agent terdaftar dan restart yang perlu.
    /// Dipanggil periodik oleh MonitorWorker.
    /// </summary>
    /// <param name="cancellationToken">Token pembatalan.</param>
    Task CheckAndRestartAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Memperbarui timestamp heartbeat terakhir untuk Agen yang diketahui.
    /// </summary>
    Task UpdateHeartbeatAsync(string sessionId, DateTimeOffset receivedAt, CancellationToken cancellationToken = default);

    /// <summary>
    /// Mendapatkan info proses Agent yang diawasi (read-only snapshot).
    /// </summary>
    IReadOnlyDictionary<int, AgentProcessInfo> GetTrackedProcesses();

    /// <summary>
    /// Apakah watchdog sedang berjalan.
    /// </summary>
    bool IsRunning { get; }
}