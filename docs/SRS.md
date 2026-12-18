# SRS — Aplikasi Monitoring Kantor

**Status:** Milestone 2 selesai pada `4676fda` dengan CI hijau. Implementasi
Milestone 3 dan test otomatis lokal selesai; DoD Tugas 3 menunggu CI remote setelah
push yang disetujui serta uji browser Windows nyata sesuai bagian 9.

**Kontrak output:** `docs/JSON-SCHEMA.md`, JSON v1 final. Kontrak transport
browser yang diusulkan: `docs/BROWSER-IPC.md` (bukan format laporan harian).

## 1. Tujuan dan Ruang Lingkup

Aplikasi Windows mencatat penggunaan satu PC dan menghasilkan satu file JSON per
hari per PC. Komponen akhirnya adalah Windows Service (Session 0), Agen pada sesi
pegawai, dan ekstensi browser. Server, dashboard, sinkronisasi beberapa PC, driver
kernel, serta perekaman isi ketikan atau percakapan berada di luar cakupan.

Milestone 2 membangun domain bersama, penulis JSON harian, rollover tengah malam,
adapter collector Agen, dan unit test. Integrasi Named Pipe Agen → Service,
Service penuh, pengawasan Agen, installer, dan pengamanan perubahan jam dikerjakan
pada tugas berikutnya.

Milestone 3 hanya membangun jalur ekstensi browser → native host → Agen: URL
lengkap tab aktif, sinyal streaming Google Meet, transport native messaging, cache
state di Agen, integrasi observasi, dan test. Named pipe internal pada milestone
ini menghubungkan native host ke Agen, **bukan** Agen ke Service. Force-install,
registrasi produksi oleh installer, dan pelaporan Service/JSON tetap di luar
cakupan Tugas 3.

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

- Satu profil yang diamati per jenis browser menjadi acceptance baseline Milestone 3;
  korelasi beberapa profil dengan proses executable yang sama belum didukung.
- Snapshot browser adalah state terbaru, bukan arsip event. Kejadian selama jalur
  browser/Agen terputus tidak direkonstruksi dan tidak dijamin tercatat.
- Sinyal Meet berarti browser mengirim media menurut statistik WebRTC lokal, bukan
  jaminan bahwa peserta remote menerimanya.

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

### Ekstensi dan transport browser — Milestone 3

- **FR-18** Mengirim URL lengkap/judul tab aktif pada Chrome, Edge, dan Firefox saat
  aktivasi, navigasi/update, perubahan fokus, startup, reconnect, dan penutupan;
  kondisi tanpa tab harus mengosongkan state, bukan mempertahankan URL lama.
- **FR-19** Menggunakan `runtime.connectNative` persisten dan full snapshot protokol
  v1 dengan ID sesi/sequence. Snapshot terbaru disimpan di `storage.session` dan
  dikirim ulang pada heartbeat/reconnect tanpa antrean historis tanpa batas.
- **FR-20** Menyediakan native host terpisah yang meneruskan pesan ke satu Agen
  melalui named pipe per-SID dengan `CurrentUserOnly`; beberapa browser harus dapat
  terhubung tanpa menjalankan collector Agen tambahan.
- **FR-21** Memvalidasi framing UTF-8, panjang maksimum 1 MiB, struktur/versi pesan,
  duplikat sequence, EOF parsial, dan malformed JSON. Error diberi konteks, stdout
  tetap bersih, dan operasi mendukung cancellation/graceful shutdown.
- **FR-22** Menyimpan snapshot pada cache Agen dengan elapsed-time TTL. Agen memakai
  timestamp sampling sendiri dan tidak memakai state setelah TTL atau restart.
- **FR-23** Memasangkan URL hanya jika proses foreground cocok dengan browser pada
  pesan; selain itu gunakan aktivitas aplikasi Win32 tanpa URL kedaluwarsa.
- **FR-24** Mendeteksi Meet hanya pada `https://meet.google.com/*` dari kenaikan
  counter `outbound-rtp` audio/video. `tab.audible` atau URL Meet saja tidak cukup;
  pengukuran basi/error harus menghapus sinyal aktif.
- **FR-25** Menggunakan sinyal Meet segar sebagai pengecualian idle dan memilih satu
  sumber rapat utama secara deterministik tanpa menghitung durasi ganda.
- **FR-26** Tidak membaca/mengirim isi media, ketikan, isi percakapan, SDP, atau
  identitas peserta. Privasi output tetap memakai sanitasi Core sebelum agregasi.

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

- **NFR-09** Ekstensi menargetkan Chrome/Edge minimum 111 dan Firefox minimum 128
  agar MAIN-world content script tersedia; tidak membuka loopback TCP. Server baru
  hanya named pipe lokal per-user untuk browser-host → Agen.
- **NFR-10** Cache dan transport aman terhadap multi-client/concurrency, memakai
  elapsed clock yang dapat diganti pada test, bounded queue/backoff, serta token
  pembatalan. Satu client gagal tidak menghentikan client lain atau collector.
- **NFR-11** Log tidak memuat URL lengkap/judul; native host tidak menulis file
  laporan. Tidak ada permission `<all_urls>` atau akses server eksternal.
- **NFR-12** Logika JavaScript murni diuji dengan `node:test` tanpa package baru;
  kontrak C# diuji xUnit dan CI Windows tetap menguji Debug serta Release.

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

- Pipe browser-host → Agen memakai nama per-SID dan `CurrentUserOnly`. Native host
  tidak menerima path output dan tidak menulis laporan; pipe ini bukan trust
  boundary SYSTEM yang baru dan tidak menggantikan desain Agen → Service Tugas 6.
- Manifest native host produksi hanya mengizinkan ID ekstensi resmi dan executable
  pada path instalasi absolut. Registrasi/force-install produksi tetap Tugas 8.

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
8. Framing terfragmentasi/multi-frame, UTF-8, batas 1 MiB, EOF parsial, malformed
   JSON/field, versi/sequence, serta tidak ada output non-protokol di stdout.
9. Multi-client, heartbeat, reconnect/backoff, TTL dengan fake elapsed clock,
   cancellation, dan kegagalan satu client tanpa menghentikan collector.
10. Semua event tab, clear/null state, coalescing snapshot, `storage.session`, dan
    pengiriman ulang state terbaru setelah reconnect.
11. Baseline/kenaikan/tetap/reset counter outbound RTP, stale/error/close, serta
    penolakan klaim rapat berdasarkan `audible` atau URL Meet saja.
12. Foreground match/mismatch, fallback tanpa URL lama, timestamp Agen, prioritas
    rapat, pengecualian idle, sanitasi privat, dan regresi JSON v1.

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

## 9. Batas dan Definisi Selesai Milestone 3

Milestone 3 tidak mencakup Named Pipe Agen → Service, Service lifecycle/pengawasan,
installer/ACL/force-install, pengamanan jam monotonic, multi-profile yang ambigu,
incognito/private browsing, Remote Desktop/fast-user-switching, atau zero data loss.

DoD otomatis mengharuskan seluruh test Milestone 2 tetap hijau, test kontrak/JS/Agen
baru lulus, build/test Debug dan Release berhasil pada CI cabang, serta tidak ada
perubahan JSON v1. Implementasi tidak dianggap memenuhi DoD Tugas 3 sampai uji nyata
pada Windows membuktikan URL lengkap diterima untuk Chrome/Edge/Firefox dan sinyal
Meet muncul/hilang sesuai pengiriman media. Reconnect, TTL, privasi, dan tidak
adanya instance collector tambahan juga diverifikasi. Force-install dan laporan
Service bukan bagian acceptance test ini.

