using System.IO.Pipelines;

namespace MonitoringKantor.Service.IPC;

/// <summary>
/// Abstraksi server pipe untuk menerima pesan dari Agen.
/// </summary>
public interface IPipeServer : IDisposable, IAsyncDisposable
{
    /// <summary>
    /// Nama pipe yang didengarkan server. Untuk manajer multi-pipe,
    /// ini adalah deskripsional (mis. "MonitoringKantor.Agent.<SID>").
    /// </summary>
    string PipeName { get; }

    /// <summary>
    /// Memulai server dan menerima koneksi sampai token pembatalan terpicu.
    /// </summary>
    Task RunAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Memastikan ada pipe yang didengarkan untuk sesi tertentu.
    /// Membuat <see cref="AgentPipeServer"/> dengan nama pipe
    /// <c>MonitoringKantor.Agent.{sessionId}</c> jika belum ada.
    /// </summary>
    void EnsurePipeForSession(string sessionId, string userSid);

    /// <summary>
    /// Menghentikan dan menghapus pipe untuk sesi tertentu.
    /// </summary>
    void RemovePipeForSession(string sessionId);
}
