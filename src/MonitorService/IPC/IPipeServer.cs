using System.IO.Pipelines;

namespace MonitoringKantor.Service.IPC;

/// <summary>
/// Abstraksi server pipe untuk menerima pesan dari Agen.
/// </summary>
public interface IPipeServer : IDisposable, IAsyncDisposable
{
    /// <summary>
    /// Nama pipe yang didengarkan server.
    /// </summary>
    string PipeName { get; }

    /// <summary>
    /// Memulai server dan menerima koneksi sampai token pembatalan terpicu.
    /// </summary>
    Task RunAsync(CancellationToken cancellationToken = default);
}
