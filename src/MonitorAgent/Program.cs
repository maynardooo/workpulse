// STUB — Milestone 1 (Scaffolding).
// Logika penuh dikerjakan di Milestone 2 (Tugas 2 rencana: port activity_logger.py
// ke C#/.NET) dan Milestone 3 (Tugas 3 dan 6 rencana).
//
// TODO (Milestone 2):
//   - Lacak aplikasi foreground (GetForegroundWindow) + nama dokumen Word/Excel/PowerPoint.
//   - Deteksi idle via GetLastInputInfo (ambang default 15 menit, bisa diubah).
//   - Sinyal rapat: Zoom memakai mic/kamera; Capability Access Manager
//     (HKCU\...\CapabilityAccessManager\ConsentStore) untuk pemakaian mic/kamera per aplikasi.
// TODO (Milestone 3):
//   - Terima URL tab aktif + sinyal streaming Google Meet dari ekstensi browser
//     (native messaging / loopback lokal).
//   - Kirim semua event ke MonitorService via Named Pipe (Agen TIDAK menulis file sendiri).
// TODO (Milestone 4):
//   - Kirim heartbeat berkala agar Service tahu bila Agen hang.

Console.WriteLine("MonitorAgent stub — Milestone 1. Belum ada logika pencatatan.");
Console.WriteLine("Tekan Ctrl+C untuk berhenti.");

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

try
{
    await Task.Delay(Timeout.Infinite, cts.Token);
}
catch (OperationCanceledException)
{
    // Berhenti normal.
}
