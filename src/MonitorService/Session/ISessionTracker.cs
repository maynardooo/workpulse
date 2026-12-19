using System.Security.Principal;

namespace MonitoringKantor.Service.Session;

/// <summary>
/// Interface untuk melacak sesi Windows pengguna (logon, logoff, lock, unlock, dll).
/// Implementasi nyata menggunakan P/Invoke WTSAPI32.dll.
/// </summary>
public interface ISessionTracker : IDisposable, IAsyncDisposable
{
    /// <summary>
    /// Event dipicu saat sesi berubah (logon, logoff, lock, unlock, dll).
    /// </summary>
    event EventHandler<SessionChangeEventArgs>? SessionChanged;

    /// <summary>
    /// Memulai pelacakan sesi (mendaftarkan notifikasi sesi, memulai message loop).
    /// </summary>
    /// <param name="cancellationToken">Token pembatalan.</param>
    /// <returns>Task yang complete saat tracker siap.</returns>
    Task StartAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Menghentikan pelacakan sesi (unregister notifikasi, stop message loop).
    /// </summary>
    /// <param name="cancellationToken">Token pembatalan.</param>
    /// <returns>Task yang complete saat tracker berhenti.</returns>
    Task StopAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Mendapatkan daftar sesi aktif saat ini (console sessions saja).
    /// </summary>
    /// <param name="cancellationToken">Token pembatalan.</param>
    /// <returns>Daftar SessionInfo untuk sesi console aktif.</returns>
    Task<IReadOnlyList<SessionInfo>> GetActiveConsoleSessionsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Mendapatkan SessionInfo untuk Session ID tertentu.
    /// </summary>
    /// <param name="sessionId">Session ID.</param>
    /// <param name="cancellationToken">Token pembatalan.</param>
    /// <returns>SessionInfo jika ditemukan, null jika tidak.</returns>
    Task<SessionInfo?> GetSessionAsync(int sessionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Mendapatkan Session ID console aktif (WTSGetActiveConsoleSessionId).
    /// </summary>
    /// <returns>Session ID console aktif, atau 0 jika tidak ada.</returns>
    int GetActiveConsoleSessionId();

    /// <summary>
    /// Mendapatkan user token untuk Session ID (WTSQueryUserToken).
    /// Caller bertanggung jawab menutup handle (CloseHandle).
    /// </summary>
    /// <param name="sessionId">Session ID.</param>
    /// <returns>Token handle (nint.Zero jika gagal).</returns>
    nint GetUserToken(int sessionId);

    /// <summary>
    /// Apakah tracker sedang berjalan.
    /// </summary>
    bool IsRunning { get; }
}