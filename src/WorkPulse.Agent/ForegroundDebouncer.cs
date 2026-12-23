using System;
using WorkPulse.Agent.Ipc;
using WorkPulse.Core.Domain;

namespace WorkPulse.Agent;

/// <summary>
/// Menangani debounce deteksi foreground window agar transisi <c>ACTIVE_APP</c>
/// hanya dikirim setelah jendela stabil selama 2 detik.
///
/// Memisahkan "deteksi perubahan → mulai/reset timer debounce" dari
/// "cek apakah timer sudah matang" sehingga pengecekan kedua berjalan
/// SETIAP tick, bukan hanya saat terjadi perubahan.
///
/// Fitur baru:
/// - FirstSeen timestamp: mengembalikan waktu first-seen (_lastWindowChangeTime) 
///   bukan waktu debounce matang, agar interval ActiveApp mulai dari saat window 
///   pertama terdeteksi, bukan saat debounce matang (~2 detik kemudian).
/// - Commit-on-switch: saat window berganti sebelum 2 detik tapi sempat bertahan 
///   ≥0.5 detik, flush jendela lama dengan ChangeTime-nya (commit-on-switch).
/// - Pisah debounce app vs title: perubahan title pada app yang sama tidak mereset 
///   timer debounce app.
/// </summary>
public sealed class ForegroundDebouncer
{
    private const double DebounceSeconds = 2.0;
    private const double MinCommitOnSwitchSeconds = 0.5; // Minimum hold untuk commit-on-switch

    private string? _lastForegroundApp;
    private string? _lastForegroundTitle;
    private DateTimeOffset? _lastWindowChangeTime;
    private ComputerState? _lastReportedState;
    private string _lastReportedApp = "";
    private string _lastReportedTitle = "";

    /// <summary>
    /// Proses satu observasi foreground window. Mengembalikan transisi yang
    /// harus dikirim ke Service, atau <c>null</c> jika tidak ada transisi baru.
    /// </summary>
    /// <returns>
    /// Tuple (App, Title, State, ChangeTime) where ChangeTime is the first-seen timestamp
    /// for commit-on-switch, or the debounce completion time for normal debounce.
    /// Returns null if no transition should be sent.
    /// </returns>
    public (string? App, string? Title, ComputerState? State, DateTimeOffset ChangeTime)? Process(
        ComputerState currentState, string app, string title, DateTimeOffset now)
    {
        if (currentState == ComputerState.ActiveApp)
        {
            // Abaikan lock screen apps - tidak laporkan sebagai ActiveApp
            if (LockScreenDetector.IsLockScreenApp(app))
            {
                _lastForegroundApp = null;
                _lastForegroundTitle = null;
                _lastWindowChangeTime = null;
                return null;
            }

            // Deteksi perubahan app (bukan title): commit-on-switch untuk app lama
            // jika app lama sudah bertahan ≥ MinCommitOnSwitchSeconds
            if (app != _lastForegroundApp)
            {
                // Jika ada app lama yang sudah stabil ≥ MinCommitOnSwitchSeconds,
                // flush app lama dengan ChangeTime-nya (commit-on-switch)
                if (_lastForegroundApp != null && _lastWindowChangeTime.HasValue &&
                    (now - _lastWindowChangeTime.Value).TotalSeconds >= MinCommitOnSwitchSeconds)
                {
                    var oldApp = _lastForegroundApp;
                    var oldTitle = _lastForegroundTitle;
                    var oldChangeTime = _lastWindowChangeTime.Value;
                    
                    // Update ke app baru DULU, lalu return transisi untuk app lama
                    _lastForegroundApp = app;
                    _lastForegroundTitle = title;
                    _lastWindowChangeTime = now;
                    
                    // Update reported fields untuk app lama yang di-flush
                    _lastReportedState = ComputerState.ActiveApp;
                    _lastReportedApp = oldApp ?? "";
                    _lastReportedTitle = oldTitle ?? "";
                    
                    return (oldApp, oldTitle, ComputerState.ActiveApp, oldChangeTime);
                }

                // App baru, reset tracking
                _lastForegroundApp = app;
                _lastForegroundTitle = title;
                _lastWindowChangeTime = now;
            }
            else if (title != _lastForegroundTitle)
            {
                // Perubahan title pada app yang sama: update title TANPA mereset timer debounce app
                _lastForegroundTitle = title;
            }

            // Cek debounce SETIAP tick (bukan hanya saat terjadi perubahan),
            // supaya timer benar-benar "matang" setelah 2 detik stabil.
            if (_lastWindowChangeTime.HasValue &&
                (now - _lastWindowChangeTime.Value).TotalSeconds >= DebounceSeconds)
            {
                var reportApp = _lastForegroundApp;
                var reportTitle = _lastForegroundTitle;
                var reportState = ComputerState.ActiveApp;
                var changeTime = _lastWindowChangeTime.Value; // First-seen time (firstSeen)

                // Dedup: hanya kirim jika state/app/title berbeda dari yang
                // terakhir terlapor, mencegah banjir JSONL.
                if (reportState != _lastReportedState ||
                    reportApp != _lastReportedApp ||
                    reportTitle != _lastReportedTitle)
                {
                    _lastReportedState = reportState;
                    _lastReportedApp = reportApp ?? "";
                    _lastReportedTitle = reportTitle ?? "";
                    return (reportApp, reportTitle, reportState, changeTime);
                }
            }
        }
        else
        {
            // Non-ActiveApp (idle, locked, sleep, shutdown): reset tracking
            // dan langsung lapor state saat ini (tidak ada debounce).
            _lastForegroundApp = null;
            _lastForegroundTitle = null;
            _lastWindowChangeTime = null;

            var reportApp = app;
            var reportTitle = title;
            var reportState = currentState;
            var changeTime = now; // Non-ActiveApp pakai waktu sekarang

            if (reportState != _lastReportedState ||
                reportApp != _lastReportedApp ||
                reportTitle != _lastReportedTitle)
            {
                _lastReportedState = reportState;
                _lastReportedApp = reportApp ?? "";
                _lastReportedTitle = reportTitle ?? "";
                return (reportApp, reportTitle, reportState, changeTime);
            }
        }

        return null;
    }

    /// <summary>
    /// Mengosongkan semua status tracking (digunakan saat capture gagal atau
    /// loop di-restart).
    /// </summary>
    public void Reset()
    {
        _lastForegroundApp = null;
        _lastForegroundTitle = null;
        _lastWindowChangeTime = null;
        _lastReportedState = null;
        _lastReportedApp = "";
        _lastReportedTitle = "";
    }

    /// <summary>
    /// Reset hanya status "already reported" saat pergantine state non-ActiveApp
    /// (idle, locked, sleep, shutdown). Ini memastikan bahwa ActiveApp pertama
    /// setelah transition akan dikirim walaupun app/nya sama dengan sebelumnya.
    /// Ini memperbaiki Temuan 4: setelah lock singkat, waktu tidak tercatat sebagai SYSTEM.
    /// </summary>
    public void ResetOnStateChange()
    {
        _lastReportedState = null;
        _lastReportedApp = "";
        _lastReportedTitle = "";
    }
}