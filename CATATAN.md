# Catatan implementasi C#/.NET — Milestone 2

> Milestone 2 selesai pada `4676fda` dengan CI hijau. Desain Milestone 3 berada
> di `docs/PLAN.md`, `docs/SRS.md`, `docs/ARCHITECTURE.md`, dan
> `docs/BROWSER-IPC.md`; kode ekstensi/native host belum diimplementasikan.

## Yang sudah jadi

- Solution .NET 8 berisi `MonitorService`, `MonitorAgent`, library bersama
  `MonitoringKantor.Core`, dan tiga proyek test xUnit.
- Core berisi immutable domain JSON v1, `DailyReportFactory`,
  `DailyReportValidator`, coordinator periode/rollover, serializer snake_case,
  dan `DailyReportWriter` atomik dengan semaphore serta cancellation.
- Agen berisi adapter foreground/idle Win32, parser dokumen Office, pembaca sinyal
  Capability Access Manager, dan mode debug lokal opt-in pada build Debug.
- `MonitoringOptions.IdleThresholdMinutes` berdefault 15 dan dapat ditimpa pada
  mode debug melalui `--idle-threshold-minutes <menit>`.
- JSON v1 dan contoh resmi tidak diubah. Test memvalidasi agregat, privasi,
  rollover satu/beberapa hari, exact-midnight, round-trip, parallel write,
  replacement, cancellation, dan error I/O.
- CI mencakup push `main` dan `feature/milestone-2-core-storage` serta matrix
  build/test Debug dan Release pada `windows-latest`; kedua konfigurasi hijau pada
  commit `4676fda`. Trigger cabang Milestone 3 ditambahkan saat implementasi.

## Penyesuaian Tugas 2

`activity_logger.py` tidak tersedia, sehingga implementasi didasarkan pada dokumen
Rencana & Eksekusi dan JSON v1, bukan port literal. Tidak ada klaim kesetaraan
dengan Python. Uji manual Windows ditunda dan bukan syarat selesai Milestone 2.

Mode debug Agen menulis ke `%LOCALAPPDATA%\\MonitoringKantor\\Debug` hanya jika
`--debug-output` diberikan pada build Debug. Mode ini sementara dan akan dihapus
setelah IPC Tugas 6; Release tidak menyediakan penulisan JSON dari Agen.

## Yang masih dikerjakan pada tugas berikutnya

- Native messaging, ekstensi browser nyata, dan pipe browser-host → Agen (Tugas 3;
  desain selesai diajukan, implementasi menunggu persetujuan).
- Named Pipe Agen → Service dan penggabungan laporan Service (Tugas 6).
- Service lifecycle/session API, peluncuran dan pengawasan Agen (Tugas 4/5).
- Pengamanan monotonic perubahan jam, heartbeat, dan retensi file (Tugas 7).
- Installer, ACL admin-only nyata, dan force-install ekstensi (Tugas 8).
- Uji native messaging/Meet pada Windows menjadi DoD Milestone 3 setelah implementasi;
  uji beberapa hari di PC berbeda tetap Tugas 9.

## Verifikasi lokal

.NET 8 SDK lokal di `/tmp/monitoring-kantor-dotnet` digunakan karena SDK tidak
tersedia sebelumnya. Build solution berhasil tanpa warning pada Debug dan Release;
seluruh unit test lulus pada kedua konfigurasi. CI remote pada branch Milestone 2
juga hijau. Tidak ada push tanpa persetujuan pengguna.
