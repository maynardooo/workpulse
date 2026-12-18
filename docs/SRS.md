# SRS — Aplikasi Monitoring Kantor

**Status:** Milestone 2 terimplementasi; build/test lokal lulus, CI remote menunggu push.

**Kontrak output:** `docs/JSON-SCHEMA.md`, JSON v1 final.

## 1. Tujuan dan Ruang Lingkup

Aplikasi Windows mencatat penggunaan satu PC dan menghasilkan satu file JSON per
hari per PC. Komponen akhirnya adalah Windows Service (Session 0), Agen pada sesi
pegawai, dan ekstensi browser. Server, dashboard, sinkronisasi beberapa PC, driver
kernel, serta perekaman isi ketikan atau percakapan berada di luar cakupan.

Milestone 2 membangun domain bersama, penulis JSON harian, rollover tengah malam,
adapter collector Agen, dan unit test. Integrasi Named Pipe, Service penuh,
ekstensi browser nyata, pengawasan Agen, installer, dan pengamanan perubahan jam
dikerjakan pada tugas berikutnya.

### Penyesuaian sumber dan DoD Tugas 2

`activity_logger.py` tidak tersedia. Implementasi karena itu merupakan realisasi
dari dokumen Rencana & Eksekusi bagian 4 dan JSON v1, **bukan port literal Python**
dan tidak mengklaim kesamaan perilaku dengan file tersebut.

DoD pengganti ditetapkan pada bagian 8. Uji manual pada PC Windows **ditunda dan
bukan syarat selesai Milestone 2**; pengguna akan melakukannya kemudian setelah
aplikasi jadi.

## 2. Istilah dan Asumsi

- `active`: komputer digunakan, termasuk rapat yang terdeteksi.
- `idle`: tidak ada input mencapai/melewati ambang dan tidak ada rapat aktif.
- Rapat adalah irisan aktivitas, bukan durasi tambahan di luar active/aplikasi.
- JSON v1 mengasumsikan satu pengguna interaktif utama per PC per hari.
- Tanggal dan rollover memakai kalender lokal PC dengan offset ISO 8601 eksplisit.
- Laporan harian v1 adalah laporan hari lengkap; snapshot hari berjalan memakai
  format/nama debug terpisah dan tidak diklaim sebagai laporan final.
- `boot_time` boleh null bila tidak diketahui, misalnya akibat Fast Startup.
- Penyebab `off` tidak selalu dapat dibedakan dari mati listrik/restart/shutdown.

## 3. Functional Requirements

### Domain dan pengumpulan

- **FR-01** Merepresentasikan state `off`, `boot`, `active`, `idle`, `locked`,
  `logged_out`, dan `sleep` sebagai periode berstempel waktu dan durasi detik.
- **FR-02** Merepresentasikan aktivitas `app`, `browser_tab`, `document`, dan
  `meeting`, event sesi, metadata harian, summary, dan agregat sesuai JSON v1.
- **FR-03** Mengumpulkan aplikasi foreground dan judulnya melalui adapter Windows;
  logika periode tidak bergantung langsung pada Win32.
- **FR-04** Mengukur waktu sejak input keyboard/mouse melalui `GetLastInputInfo`.
  `MonitoringOptions.IdleThresholdMinutes` berdefault 15 menit dan harus positif;
  mode debug Agen dapat menimpanya melalui `--idle-threshold-minutes <menit>`.
- **FR-05** Menentukan state Agen: rapat aktif selalu `active`; tanpa rapat,
  waktu idle di bawah ambang adalah `active`, sedangkan pada/di atas ambang adalah
  `idle`. Adapter session/power Service dapat menentukan state lainnya.
- **FR-06** Mengambil nama dokumen Word, Excel, dan PowerPoint dari informasi
  jendela yang tersedia tanpa membaca isi dokumen.
- **FR-07** Menerima sinyal Zoom/Capability Access Manager dan kontrak sinyal
  Meet/URL browser melalui abstraksi. Implementasi ekstensi dan transportnya
  tetap menjadi Tugas 3.
- **FR-08** Menutup periode lama saat observasi berubah, menggabungkan observasi
  yang sama, dan menolak timestamp mundur atau periode negatif/nol. Penanganan
  perubahan jam sistem yang lebih kuat tetap menjadi Tugas 7.

### Rollover dan agregasi

- **FR-09** Memotong state/activity terbuka tepat pada setiap tengah malam lokal,
  menyelesaikan hari lama, lalu memulai hari baru dengan kondisi yang sama.
- **FR-10** Memproses beberapa hari yang terlewat secara berurutan. Event tepat
  pukul midnight masuk hari baru; akhir hari lama ditulis sebagai midnight hari
  berikutnya dengan offset lokal yang benar.
- **FR-11** Menghitung summary dari periode final, bukan counter independen:
  total state 86400 detik, state kontinu tanpa overlap, activity hanya di dalam
  `active`, dan `meeting_seconds` termasuk active serta total aplikasi.
- **FR-12** Mengagregasi aplikasi berdasarkan `app`, URL berdasarkan
  `(url, browser)`, dan dokumen berdasarkan `(document, application)`.

### Output dan privasi

- **FR-13** Menulis `schema_version: "1.0"`, field snake_case, timestamp ISO 8601
  ber-offset, durasi integer, serta nama file `YYYY-MM-DD.json` persis seperti v1.
- **FR-14** Menerbitkan laporan v1 hanya setelah hari lengkap dan tervalidasi.
  Writer menolak laporan yang melanggar invariant.
- **FR-15** Menulis atomically melalui file sementara pada folder yang sama,
  flush, lalu replace/move. Operasi bersamaan diserialisasi dan mendukung
  pembatalan/graceful shutdown.
- **FR-16** Pada `privacy_mode: true`, menghilangkan `window_title`, `title`,
  `url`, `document`, dan `meeting_url` sebelum agregasi/serialisasi, serta
  menghasilkan `totals_by_url` dan `totals_by_document` sebagai array kosong.
- **FR-17** Menyediakan mode debug Agen yang opt-in hanya pada build Debug untuk
  menulis output uji lokal. Build Release tidak menyediakan mode penulisan Agen.
  Mode sementara ini dihapus setelah jalur IPC Tugas 6 tersedia.

## 4. Non-Functional Requirements

- **NFR-01** Target .NET 8, nullable dan implicit usings aktif, hanya Windows untuk
  adapter OS. Core tetap platform-neutral agar mudah diuji.
- **NFR-02** Business logic murni dipisahkan dari Win32/registry/filesystem melalui
  interface, immutable records/enum, dan clock yang dapat diganti pada test.
- **NFR-03** Tidak ada catch kosong. Error I/O/syscall dicatat oleh komposisi aplikasi
  dengan konteks atau dibungkus dengan path/tanggal/operasi lalu diteruskan.
- **NFR-04** Akses writer diserialisasi dengan `SemaphoreSlim`; asynchronous API
  menerima `CancellationToken` dan tidak memblokir thread secara sembarangan.
- **NFR-05** Tidak menambah package pihak ketiga; gunakan BCL/`System.Text.Json`
  dan xUnit yang sudah digunakan proyek.
- **NFR-06** Sampling berkala tidak membuat file ditulis pada setiap poll; laporan
  ditulis pada finalisasi/rollover dan snapshot debug sesuai kebutuhan.
- **NFR-07** Ketahanan terhadap crash/power loss dan rotasi file lama disempurnakan
  pada Tugas 7. Milestone 2 tidak mengklaim zero data loss.
- **NFR-08** CI membangun dan menguji Debug serta Release pada Windows untuk
  mencegah perbedaan konfigurasi dan memastikan cabang mode debug terkompilasi.

## 5. Batas Keamanan dan Folder

- Folder produksi: `C:\ProgramData\MonitoringKantor\Data\`.
- Writer menerima path dari komposisi Service, bukan dari pesan Agen, dan tidak
  memperlonggar ACL. Installer Tugas 8 membuat folder, menonaktifkan inheritance,
  serta memberi akses hanya kepada `SYSTEM` dan `Administrators`.
- Pengujian ACL Windows nyata merupakan acceptance test Tugas 8, bukan klaim DoD
  Milestone 2. Test Milestone 2 memeriksa pemisahan konfigurasi debug/produksi.
- Debug memakai `%LOCALAPPDATA%\MonitoringKantor\Debug`, bersifat data uji yang
  dapat diakses pengguna, dan tidak pernah menjadi lokasi produksi.
- Normal produksi: hanya Service menulis folder admin-only. Pengecualian debug
  lokal berakhir ketika IPC Tugas 6 selesai.

## 6. Acceptance Criteria Otomatis

Test harus mencakup:

1. Idle sebelum/pada/sesudah ambang dan rapat sebagai pengecualian idle.
2. Pergantian aplikasi/dokumen/URL, penggabungan observasi sama, dan penolakan
   periode tidak valid.
3. Semua total state/activity/aplikasi/URL/dokumen/rapat serta contoh JSON v1.
4. Rollover activity/meeting, event tepat midnight, beberapa hari, dan offset lokal.
5. Privasi, penghilangan field null, nama file, validasi, dan round-trip JSON.
6. Atomic replace, penulisan paralel, cancellation, dan error I/O berkonteks.
7. Build Debug dan Release; Release tidak mengekspos mode debug Agen.

## 7. Di Luar Cakupan Milestone 2

Named Pipe dan protokol pesan, native messaging nyata, Service lifecycle/session
API penuh, peluncuran/pengawasan Agen, installer dan ACL installer, auto-restart,
retensi/rotasi file lama, proteksi perubahan jam monotonic, uji antivirus,
Remote Desktop/fast-user-switching, dan uji manual Windows.

## 8. Definisi Selesai Milestone 2

Milestone 2 selesai bila:

- Core domain, aggregator, serializer, writer atomik, dan rollover diimplementasikan
  sesuai SRS/arsitektur serta menghasilkan JSON v1 yang konsisten.
- Adapter collector Windows dan mode debug opt-in tersedia pada Agen Debug; Release
  tetap tidak menulis JSON dari Agen.
- Unit test xUnit untuk seluruh acceptance criteria otomatis lulus.
- `dotnet build` dan `dotnet test` lulus pada **Debug dan Release** di CI Windows,
  termasuk untuk branch `feature/milestone-2-core-storage`.
- Tidak ada exception yang ditelan, race penulisan yang diketahui, atau perubahan
  kontrak JSON v1 tanpa persetujuan.
- Dokumen menyatakan keterbatasan yang tersisa untuk tugas berikutnya.

Uji manual PC Windows, perbandingan dengan Python, ACL installer, dan uji end-to-end
Service/Agen bukan syarat selesai milestone ini.

