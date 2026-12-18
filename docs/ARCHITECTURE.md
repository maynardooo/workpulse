# ARCHITECTURE — Aplikasi Monitoring Kantor

**Status:** Milestone 2 terimplementasi; build/test lokal lulus, CI remote menunggu push.

**Referensi:** `docs/SRS.md` dan kontrak `docs/JSON-SCHEMA.md` v1.

## 1. Prinsip dan Batas Komponen

Solusi akhir tetap tiga komponen: Windows Service sebagai penjaga/penulis,
Agen pada sesi pegawai sebagai collector, dan ekstensi browser sebagai sumber URL
serta sinyal Meet. Core library memisahkan business logic dari API Windows.

```mermaid
graph TD
    E[Ekstensi browser<br/>Tugas 3] -->|native messaging / loopback| A[MonitorAgent]
    A -->|Named Pipe<br/>Tugas 6| S[MonitorService<br/>Session 0 / SYSTEM]
    A --> C[MonitoringKantor.Core]
    S --> C
    C --> W[DailyReportWriter]
    S --> D[C:\ProgramData\MonitoringKantor\Data]
    A -. hanya Debug opt-in, sementara .-> G[%LOCALAPPDATA%\MonitoringKantor\Debug]
    W -. dipakai Service pada integrasi Tugas 6 .-> D
```

Trust boundary berada antara proses pengguna (ekstensi/Agen) dan Service SYSTEM.
Pesan pengguna tidak boleh memilih path output produksi. Core tidak mengetahui
Named Pipe, Win32, registry, atau identity pengguna.

## 2. Struktur Proyek

```text
src/MonitoringKantor.Core/
├── Domain/
│   ├── MonitoringTypes.cs
│   ├── AgentObservation.cs
│   ├── DailyActivityReport.cs
│   ├── DailyReportFactory.cs
│   └── DailyReportValidator.cs
├── Collection/
│   ├── IMonitoringCollector.cs
│   └── MonitoringCoordinator.cs
└── Storage/
    ├── IDailyReportStore.cs
    ├── DailyReportWriter.cs
    └── DailyReportSerializer.cs
tests/MonitoringKantor.Core.Tests/
```

`MonitorAgent` dan `MonitorService` mereferensikan Core. Proyek test baru juga
mereferensikan Core. Test collector Windows dapat tetap berada di
`MonitorAgent.Tests`; tidak ada package pihak ketiga baru.

## 3. Domain Model

Gunakan immutable records dan enum untuk `MachineState`, `ActivityType`,
`SessionEventType`, `StatePeriod`, `ActivityPeriod`, `SessionEvent`,
`DailySummary`, dan `DailyActivityReport`. Model menyimpan nilai yang sama dengan
JSON v1; serializer memetakan enum dan nama field ke snake_case.

`AgentObservation` berisi timestamp, aplikasi/judul foreground, dokumen opsional,
durasi sejak input terakhir, detail browser opsional, dan sinyal rapat opsional.
Clock dan timezone merupakan dependensi eksplisit, bukan pemanggilan
`DateTime.Now` tersebar.

`DailyReportFactory` menghitung seluruh summary dari periode final dan
`DailyReportValidator` memvalidasi invariant laporan. Tidak ada counter agregat
independen yang dapat berbeda dari detail. Kunci agregat adalah `app`,
`(url, browser)`, dan `(document, application)`.

## 4. Collection dan Koordinasi Periode

Adapter Agen mengisolasi:

- `GetForegroundWindow` serta query proses/judul jendela;
- `GetLastInputInfo` untuk idle;
- pembacaan nama dokumen dari judul Office tanpa isi dokumen;
- registry Capability Access Manager/sinyal Zoom;
- kontrak penerima URL dan Meet yang transportnya dibangun pada Tugas 3.

`MonitoringCoordinator` menerima observasi berurutan. Observasi sama memperpanjang
periode terbuka; perubahan menutup periode lama pada timestamp baru dan membuka
periode berikutnya. Periode nol tidak dibuat. Timestamp mundur ditolak dengan
konteks sampai pengamanan monotonic Tugas 7 dirancang.

Aturan state Agen:

```text
meeting aktif                   → active
bukan meeting dan idle < ambang → active
bukan meeting dan idle ≥ ambang → idle
```

State locked/logged_out/sleep/off/boot berasal dari adapter session/power Service
pada tugas terkait; model dan agregator sudah mendukungnya.

## 5. Rollover Tengah Malam

Rollover dipicu saat observasi baru melewati batas hari lokal. Coordinator:

1. Menentukan setiap midnight antara observasi terakhir dan observasi baru.
2. Memotong state dan activity terbuka tepat pada midnight, termasuk rapat.
3. Memfinalkan hari lama dan mengirimkannya ke `IDailyReportStore`.
4. Membuka hari baru dengan kondisi yang sama.
5. Mengulangi langkah tersebut untuk setiap hari yang terlewat.
6. Menerapkan observasi baru pada hari terbaru.

Midnight menjadi `end` hari lama sekaligus `start` hari baru; event tepat midnight
masuk hari baru. Hari lengkap harus 86400 detik pada hari kalender normal. Perubahan
offset/DST bukan fokus Windows lokal tahap ini dan pengamanan jam tetap Tugas 7.

Laporan JSON v1 hanya diterbitkan setelah hari lengkap. Saat Agen berhenti sebelum
midnight, coordinator tidak mengarang state masa depan. Snapshot debug hari berjalan
menggunakan nama/format debug terpisah, bukan `YYYY-MM-DD.json` final.

## 6. Storage dan Serialisasi

`DailyReportSerializer` memakai `System.Text.Json` dengan konvensi snake_case,
string enum lowercase, timestamp offset ISO 8601, durasi integer, dan penghilangan
field opsional null. Serializer tidak menghitung summary; input harus sudah valid.

`DailyReportWriter`:

- memvalidasi laporan sebelum menyentuh filesystem;
- memilih nama `YYYY-MM-DD.json` dari tanggal laporan;
- membuat file sementara unik pada folder tujuan yang sama;
- menulis dan flush asynchronous dengan `CancellationToken`;
- melakukan atomic replace/move lalu membersihkan temp file pada kegagalan;
- membungkus error I/O dengan operasi, path, dan tanggal tanpa menelannya;
- menggunakan `SemaphoreSlim` untuk mencegah penulisan bersamaan merusak file.

Writer tidak memilih ACL dan tidak menerima path dari pesan Agen. Konfigurasi path
produksi diberikan oleh Service; writer hanya beroperasi pada path tersebut.

## 7. Privasi

Privasi diterapkan pada pembentukan observasi/periode, sebelum agregasi dan
serialisasi. Pada mode privat, judul jendela/tab, URL, URL rapat, dan dokumen tidak
masuk ke model laporan. Akibatnya agregat URL/dokumen tetap ada sebagai array kosong,
sementara nama aplikasi dan waktu tetap tercatat.

## 8. Mode Debug Agen Sementara

Mode debug hanya dikompilasi pada konfigurasi Debug dan harus diaktifkan eksplisit
melalui argumen CLI. Default-nya `%LOCALAPPDATA%\MonitoringKantor\Debug`; output
ini bukan data produksi dan tidak admin-only. Debug memakai coordinator, factory,
serializer, dan writer yang sama agar hasil uji relevan terhadap Service nanti.

Build Release tidak memiliki mode penulisan Agen. Setelah Named Pipe Tugas 6
berfungsi, mode sementara ini dihapus dan semua data produksi mengalir melalui
Agen → Service → JSON. Tidak ada integrasi IPC yang ditarik ke Milestone 2.

## 9. Folder Admin-Only

Lokasi produksi `C:\ProgramData\MonitoringKantor\Data\` dibuat installer Tugas 8.
Installer mematikan inheritance dan memberi akses hanya kepada `SYSTEM` dan
`Administrators`. Service menolak konfigurasi output yang berasal dari Agen.

Milestone 2 hanya menguji pemisahan konfigurasi path debug/produksi dan perilaku
writer. Pemeriksaan ACL terhadap akun pegawai biasa merupakan acceptance test
installer Tugas 8, bukan klaim selesai pada milestone ini.

## 10. Unit Test

- `DailyReportFactoryTests`: invariant, threshold idle, rapat, agregat, privasi.
- `MonitoringCoordinatorTests`: transisi observasi, rollover satu/beberapa hari,
  event tepat midnight, meeting lintas hari, dan timestamp tidak valid.
- `DailyReportSerializerTests`: contoh v1, round-trip, snake_case, null/enum.
- `DailyReportWriterTests`: nama/path, atomic replace, concurrency, cancellation,
  pembersihan temp file, dan error I/O berkonteks.
- `MonitorAgent.Tests`: parser judul Office, aturan collector dengan fake adapter,
  dan pemisahan mode Debug/Release tanpa bergantung pada desktop interaktif CI.

## 11. Continuous Integration

Workflow Windows diperluas agar push pada `main` dan
`feature/milestone-2-core-storage` memicu CI, sementara pull request ke `main`
tetap diuji. Build dan test memakai matrix `Debug` dan `Release`; restore/build/test
dijalankan untuk setiap konfigurasi dengan `--configuration ${{ matrix.configuration }}`
dan `--no-restore`/`--no-build` yang sesuai.

Kedua konfigurasi wajib hijau. Ini memastikan kode mode debug terkompilasi sekaligus
membuktikan Release tetap dapat dibangun dan diuji tanpa mode tersebut.

## 12. Keputusan yang Ditunda

Protokol Named Pipe/native messaging, Service lifecycle/session API penuh,
peluncuran dan heartbeat Agen, pengamanan jam monotonic, retensi file, ACL installer,
auto-restart, force-install ekstensi, serta uji manual Windows. Tidak ada desain
atau implementasi tugas tersebut yang dianggap selesai di Milestone 2.

