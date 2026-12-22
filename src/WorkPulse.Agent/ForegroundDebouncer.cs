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
/// </summary>
public sealed class ForegroundDebouncer
{
    private const double DebounceSeconds = 2.0;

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
    public (string? App, string? Title, ComputerState? State)? Process(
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

            // Deteksi perubahan jendela/app: mulai ulang timer debounce.
            if (app != _lastForegroundApp || title != _lastForegroundTitle)
            {
                _lastForegroundApp = app;
                _lastForegroundTitle = title;
                _lastWindowChangeTime = now;
            }

            // Cek debounce SETIAP tick (bukan hanya saat terjadi perubahan),
            // supaya timer benar-benar "matang" setelah 2 detik stabil.
            if (_lastWindowChangeTime.HasValue &&
                (now - _lastWindowChangeTime.Value).TotalSeconds >= DebounceSeconds)
            {
                var reportApp = _lastForegroundApp;
                var reportTitle = _lastForegroundTitle;
                var reportState = ComputerState.ActiveApp;

                // Dedup: hanya kirim jika state/app/title berbeda dari yang
                // terakhir terlapor, mencegah banjir JSONL.
                if (reportState != _lastReportedState ||
                    reportApp != _lastReportedApp ||
                    reportTitle != _lastReportedTitle)
                {
                    _lastReportedState = reportState;
                    _lastReportedApp = reportApp ?? "";
                    _lastReportedTitle = reportTitle ?? "";
                    return (reportApp, reportTitle, reportState);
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

            if (reportState != _lastReportedState ||
                reportApp != _lastReportedApp ||
                reportTitle != _lastReportedTitle)
            {
                _lastReportedState = reportState;
                _lastReportedApp = reportApp ?? "";
                _lastReportedTitle = reportTitle ?? "";
                return (reportApp, reportTitle, reportState);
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