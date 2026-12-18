# Catatan implementasi C#/.NET — Milestone 2

> Milestone 2 selesai pada `4676fda` dengan CI hijau. Implementasi Milestone 3 dan
> test otomatis lokal selesai. DoD Tugas 3 masih menunggu CI remote setelah push yang
> disetujui dan uji browser Windows nyata pada `docs/DEVELOPMENT-BROWSER.md`.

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

## Implementasi Milestone 3

- `MonitoringKantor.Browser` berisi kontrak/validasi protocol v1, framing 1 MiB,
  cache TTL, handler koneksi, dan buffer snapshot terbaru dengan test xUnit.
- `MonitorAgent.NativeHost` memakai native messaging persisten, ping 15 detik,
  reconnect/backoff, dan pipe per-SID. `BrowserPipeServer` menerima multi-client.
- Ekstensi Chrome/Edge/Firefox dibangun dari shared logic ke `src/Extension/dist`;
  URL aktif memakai full snapshot dan Meet memakai metadata `outbound-rtp`.
- Collector memetakan foreground/URL dan prioritas rapat. Release hanya receiver;
  mode Debug tetap satu-satunya penulis snapshot lokal Agen.
- Template manifest, registrasi HKCU development, checklist Windows, dan job CI
  ekstensi tersedia. Tidak ada installer/force-install atau jalur Agen → Service.

## Yang masih dikerjakan pada tugas berikutnya

- CI remote dan uji native messaging/Meet Windows untuk menilai DoD Milestone 3.
- Named Pipe Agen → Service dan penggabungan laporan Service (Tugas 6).
- Service lifecycle/session API, peluncuran dan pengawasan Agen (Tugas 4/5).
- Pengamanan monotonic perubahan jam, heartbeat, dan retensi file (Tugas 7).
- Installer, ACL admin-only nyata, dan force-install ekstensi (Tugas 8).
- Uji beberapa hari di PC berbeda tetap Tugas 9.

## Verifikasi Milestone 2

.NET 8 SDK lokal di `~/.dotnet/dotnet` (versi 8.0.428) digunakan untuk build dan
test. Build solution berhasil tanpa warning pada Debug dan Release; seluruh unit test
lulus pada kedua konfigurasi. CI remote pada branch Milestone 2 juga hijau. Tidak ada
push tanpa persetujuan pengguna.

## Verifikasi Milestone 3

- `~/.dotnet/dotnet build` berhasil tanpa warning pada Debug dan Release.
- Debug: 65 test .NET lulus (18 Core + 27 Browser + 19 Agent + 1 Service).
- Release: 60 test .NET lulus (18 Core + 27 Browser + 14 Agent + 1 Service).
- `node --test tests/Extension.Tests/`: 13 test lulus; build tiga paket browser valid.
- Test integrasi named pipe hanya berjalan pada Windows. Lingkungan Linux tidak
  mengeksekusi pipe Windows nyata; CI Windows dan checklist manual tetap wajib.
- CI remote belum dijalankan karena branch belum di-push. Tidak ada klaim DoD Tugas 3.
