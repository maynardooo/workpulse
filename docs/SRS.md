# SRS — Aplikasi Monitoring Kantor

**Status:** Milestone 2 selesai pada `4676fda` dengan CI hijau. Milestone 3 selesai
di cabang `feature/milestone-3-browser-extension` (HEAD `34ccb1e`) dengan test
otomatis lokal lulus. Milestone 4 (Tugas 4/5) berada di tahap desain. Implementasi
disetujui pengguna dan dikerjakan dengan Reasoning Effort **Medium**.

**Kontrak output:** `docs/JSON-SCHEMA.md`, JSON v1 final. Kontrak transport
browser: `docs/BROWSER-IPC.md` (bukan format laporan harian). Rencana Milestone 4:
`docs/PLAN.md`.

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

Milestone 4 (Tugas 4/5) membangun Windows Service penuh di Session 0 (SYSTEM) yang:
- Mengelola lifecycle service (start/stop/pause/continue, shutdown, recovery).
- Mendengarkan event sesi Windows (logon/logoff/lock/unlock/remote connect/disconnect)
  untuk mengetahui kapan pengguna interaktif login/keluar.
- Meluncurkan `MonitorAgent` di sesi pengguna yang login (user session) menggunakan
  `CreateProcessAsUser` / `WTSQueryUserToken` dengan token sesi yang benar.
- Mengawasi (watchdog) proses Agen: process liveness, restart otomatis bila Agen
  hang/crash, exponential backoff, dan batas percobaan per jam.
- Menyediakan Session API internal untuk koordinasi state (siapa user aktif, SID,
  session ID, desktop interaktif).

**Catatan batas Milestone 4:** Named Pipe Agen → Service dan protokol pesan (Tugas 6),
pengamanan monotonic clock/heartbeat terstruktur/retensi file (Tugas 7), installer/ACL
admin-only/force-install ekstensi (Tugas 8), multi-user/Fast User Switching/Remote
Desktop >1 session (di luar cakupan).

Tugas 6 menambahkan kontrak Named Pipe Agen → Service sebagai transport produksi
untuk observasi Agen, tanpa mengubah JSON v1. Service tetap satu-satunya penulis
file laporan; Agen hanya mengirim observasi.

### Penyesuaian sumber dan DoD Tugas 2

`activity_logger.py` tidak tersedia. Implementasi karena itu merupakan realisasi
dari dokumen Rencana & Eksekusi bagian 4 dan JSON v1, **bukan port literal Python**
dan tidak mengklaim kesamaan perilaku dengan file tersebut.

DoD pengganti ditetapkan pada bagian 8. Uji manual pada PC Windows **ditunda dan
bukan syarat selesai Milestone 2**; pengguna akan melakukannya kemudian setelah
aplikasi jadi.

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

### Service Lifecycle dan Session Management — Milestone 4

- **FR-27** Service berjalan sebagai `LocalSystem` di Session 0 dan menggunakan
  `Microsoft.Extensions.Hosting.WindowsServices` (Worker Service).
- **FR-28** Service mendaftarkan notifikasi sesi via `WTSRegisterSessionNotification`
  dan menangani `WM_WTSSESSION_CHANGE` melalui hidden window pada dedicated STA thread
  dengan message loop untuk event: `WTS_SESSION_LOGON`, `WTS_SESSION_LOGOFF`,
  `WTS_SESSION_LOCK`, `WTS_SESSION_UNLOCK`, `WTS_SESSION_REMOTE_CONTROL`,
  `WTS_CONSOLE_CONNECT`, `WTS_CONSOLE_DISCONNECT`. Hanya console session (Session 1+)
  yang diproses; Session 0 diabaikan.
- **FR-29** Saat `WTS_SESSION_LOGON` (console session): Service mendapatkan user token
  via `WTSQueryUserToken(sessionId)`, membangun environment block via
  `CreateEnvironmentBlock`/`DestroyEnvironmentBlock`, dan meluncurkan `MonitorAgent.exe`
  di sesi pengguna menggunakan `CreateProcessAsUser` dengan flag:
  `CREATE_UNICODE_ENVIRONMENT | CREATE_NO_WINDOW | CREATE_NEW_PROCESS_GROUP`
  (tanpa `DETACHED_PROCESS`), working directory folder instalasi Agen, desktop
  `WinSta0\Default` via `PROC_THREAD_ATTRIBUTE_DESKTOP` pada `STARTUPINFOEX`,
  dan argumen opsional `--agent-id <SID>`.
- **FR-30** Saat `WTS_SESSION_LOGOFF` / `WTS_SESSION_LOCK`: Service meminta shutdown
  polite pada Agen yang bersangkutan (melalui mekanisme yang didefinisikan Tugas 6;
  pada M4 watchdog memantau process liveness saja). Agen yang tidak keluar dalam
  waktu wajar ditandai untuk restart.
- **FR-31** Service memelihara daftar proses Agen yang hidup per SID: PID, waktu mulai,
  jumlah restart, last heartbeat (process liveness check via `Process.HasExited`/
  `WaitForExit` dan WMI/EventLog untuk deteksi crash).

### Watchdog dan Restart Policy — Milestone 4

- **FR-32** Watchdog memeriksa liveness tiap interval (default 30 detik via konfigurasi
  `SessionPollIntervalSeconds`). Jika proses Agen tidak ditemukan (`HasExited` atau
  crash WMI/EventLog): restart otomatis dengan exponential backoff (base 5s, max 5 menit)
  dan maksimal 5 restart per jam per SID.
- **FR-33** Jika melebihi batas restart per jam: Service berhenti mencoba restart
  Agen tersebut, mencatat error kritis ke EventLog, dan memerlukan intervensi manual.
  Counter restart direset per jam.
- **FR-34** Pada shutdown Service (`CancellationToken` dari `IHostApplicationLifetime`):
  Service mengirim `CTRL_SHUTDOWN_EVENT` ke semua proses Agen via
  `GenerateConsoleCtrlEvent` (membutuhkan `CREATE_NEW_PROCESS_GROUP` saat launch),
  menunggu maksimal 10 detik, lalu `TerminateProcess` sebagai last resort.

### Named Pipe dan Protokol Pesan — Tugas 6

- **FR-37** Service membuat Named Pipe server per-SID bernama `MonitoringKantor.Agent.<SID>`
  di Session 0 dan menerima koneksi dari Agen di sesi pengguna yang sesuai.
- **FR-38** Agen berperan sebagai pipe client per-SID; arah komunikasi Agen → Service
  untuk mengirim observasi, dan Service → Agen untuk `ack` atau `error`.
- **FR-39** Pipe menggunakan ACL yang dibatasi ke identitas Agen spesifik untuk SID itu
  dan `SYSTEM`; tidak menggunakan `Everyone` atau longgar.
- **FR-40** Protokol pesan memakai format JSON v1 untuk `AgentObservation`, tanpa menambah
  field skema laporan harian, dengan framing length-prefix 4 byte little-endian dan
  batas 1 MiB per pesan, konsisten dengan `docs/BROWSER-IPC.md` §3.
- **FR-41** Handshake awal menggunakan pola JSON v1: Agen mengirim `hello` berisi
  `protocol_version`, `type`, `session_id`, dan `sent_at`; Service menjawab `welcome`
  berisi `protocol_version`, `type`, dan `session_id`.
- **FR-42** Service adalah satu-satunya validator: parsing JSON, reject field tidak dikenali,
  menentukan path output, dan memutuskan koneksi jika Agen mengirim path/argumen tidak valid.
- **FR-43** Service tidak mempercayai nama file, path, atau ACL yang datang dari Agen;
  log hanya diagnostik trust-boundary/pipe lifecycle dan tidak memuat URL/title.
- **FR-44** `MonitorWorker` menerima `observation` dan meneruskan ke `DailyReportStore`;
  Service mendukung banyak pipe bersamaan (satu per SID).
- **FR-45** Jika pipe putus, watchdog menandai sesi; Agen reconnect dengan backoff
  eksponensial yang memakai `RestartPolicyOptions` yang sudah ada
  (`BaseDelaySeconds`, `MaxDelaySeconds`, `MaxAttemptsPerHour`).

### Heartbeat dan Pengamanan Jam — Tugas 7

- **FR-46** Setiap pesan Agen menyertakan `monotonic_sequence` berurutan monotonik
  per SID selama koneksi hidup. Service memakai urutan ini untuk menolak atau menerima
  observasi, bukan murni `sent_at`.
- **FR-47** Agen tidak boleh mengurangi `monotonic_sequence` dari pesan sebelumnya
  untuk SID yang sama; Service menolak pesan yang melanggar urutan dan mencatat
  konteks (`session_id`, `sequence` sebelumnya, `sequence` baru).
- **FR-48** Heartbeat terstruktur menggunakan tipe pesan `heartbeat` yang hanya
  berisi identitas sesi, `monotonic_sequence`, dan `sent_at`. Heartbeat tidak
  membawa data aktivitas, URL, title, atau dokumen.
- **FR-49** Service menjawab `heartbeat_ack` untuk setiap `heartbeat` yang valid.
- **FR-50** Watchdog mendeteksi Agen **hang** bila pipe masih hidup tetapi heartbeat
  tidak diterima selama `heartbeat_timeout_seconds` konfigurasi. Deteksi ini
  memicu restart policy yang sama seperti proses mati.
- **FR-51** Watchdog tetap memakai liveness proses (`IAgentLauncher.IsProcessAlive`)
  sebagai truth source tambahan; heartbeat bersifat opsional untuk korelasi cepat.
- **FR-52** Service memotong periode sehari tepat pada midnight lokal dari observasi
  terbaru, tetapi tidak membuat periode negatif atau nol ketika urutan event masih
  konsisten meski `sent_at` melompat.

### Konfigurasi dan Logging — Milestone 4

- **FR-35** Konfigurasi dibaca dari `appsettings.json` di folder instalasi Service:
  `AgentExePath`, `AgentWorkingDir`, `RestartPolicy` (baseDelay, maxDelay,
  maxAttemptsPerHour), `SessionPollIntervalSeconds` (default 30s).
- **FR-36** Logging memakai Serilog: sink EventLog (Windows) dan file rotating di
  `%PROGRAMDATA%\MonitoringKantor\Logs\Service\` (folder dibuat Service, ACL
  tidak diatur M4). Log tidak memuat URL/title; hanya diagnostik lifecycle.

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

### Non-Functional Requirements — Milestone 4

- **NFR-13** Service harus testable tanpa desktop interaktif: semua dependency Windows
  (WTSAPI, CreateProcessAsUser, dll) dibungkus di interface (`IWtsApi`,
  `IProcessManager`, `IClock`) dengan implementasi fake untuk unit test.
- **NFR-14** Semua handle Windows (`WTSQueryUserToken` → `CloseHandle`,
  `CreateEnvironmentBlock` → `DestroyEnvironmentBlock`, process/thread handles)
  dibungkus di `SafeHandle` atau `IDisposable` untuk cleanup deterministik; tidak
  ada kebocoran handle/token.
- **NFR-15** Race condition pada state bersama Service (daftar Agen, session state)
  dicegah dengan `lock`/`SemaphoreSlim`/`Channel<T>`; semua loop async mendukung
  `CancellationToken` untuk graceful shutdown.
- **NFR-16** Exception pada syscall/I/O/jaringan tidak ditelan; setiap catch harus
  log dengan konteks (Win32 error code, operasi, SID, path) atau dibungkus
  `throw new ...Exception("konteks", ex)`.
- **NFR-17** Service log hanya diagnostik lifecycle (start/stop, session change,
  agent launch/restart, shutdown); **tidak** memuat URL, title, atau payload data
  pengguna.
- **NFR-18** Build/test Debug dan Release lulus pada CI Windows; trigger cabang
  `feature/milestone-4-service` ditambahkan ke workflow.
- **NFR-19** Fast User Switching / multi-user console >1 session: M4 hanya mendukung
  satu user console aktif. `WTSEnumerateSessions` filter `WTSActive` +
  `WTS_CONSOLE_CONNECT`. Multi-user dinyatakan out-of-scope; dokumentasikan
  keterbatasan.
- **NFR-20** Tugas 7 memperkenalkan validator urutan `monotonic_sequence` per SID
  dan mekanisme retensi file berbasis umur di `C:\ProgramData\MonitoringKantor\Data\`
  tanpa mengubah JSON v1 atau ACL installer.

- **NFR-21** Tugas 8 menambahkan installer dan policy deployment tanpa mengubah
  JSON v1 atau logika Service/Agen yang sudah ada.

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
- Pipe Agen → Service pada Tugas 6 juga memakai nama per-SID dan ACL terbatas;
  Service memvalidasi semua pesan dan menolak input yang tidak dikenali.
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

### Acceptance Criteria Otomatis — Milestone 4

13. `SessionTracker` fake: sequence logon→logoff, lock→unlock, multiple sessions,
    deteksi console session, cleanup on stop, reconnection handling.
14. `AgentLauncher` fake: launch dengan token/environment/working dir/command line
    benar; failure cases (token invalid, exe not found, access denied).
15. `AgentWatchdog` fake: process exit detection, restart backoff, max attempts/hour,
    graceful shutdown wait, cancellation token honored.
16. `MonitorWorker` integration (fake deps): startup enumerate, logon→launch,
    logoff→stop, lock→suspend, unlock→resume, watchdog restart, shutdown sequence.
17. Semua test Milestone 2 & 3 tetap lulus; JSON v1/example tidak berubah.
18. Build/test Debug dan Release lulus lokal dan CI Windows pada cabang
    `feature/milestone-4-service`.

### Acceptance Criteria Otomatis — Tugas 6

19. Framing length-prefix 4 byte little-endian, multi-frame, UTF-8, batas 1 MiB, EOF parsial,
    JSON/field tidak valid, duplikat sequence, sesi baru, dan tipe pesan `hello`/`welcome`/`observation`/`ack`/`error`.
20. Trust boundary: Service reject path/argumen tidak valid, tidak percaya nama file/ACL dari Agen,
    dan log tanpa URL/title.
21. Multi-pipe per-SID, reconnect backoff, cancellation, dan kegagalan satu client tanpa menghentikan Service.

### Acceptance Criteria Otomatis — Tugas 7

22. Validator urutan `monotonic_sequence`: pesan valid diterima, pesan duplikat diabaikan,
    pesan melanggar urutan ditolak, dan log berisi konteks yang cukup.
23. Heartbeat: tipe `heartbeat` dan `heartbeat_ack` valid, timeout watchdog memicu restart,
    dan Agen hang terdeteksi sebelum percobaan restart.
24. Retensi: file di luar `retention_days` dihapus, file hari berjalan tidak dihapus,
    log retensi tidak memuat data pengguna, dan operasi aman terhadap penulisan lain.

### Acceptance Criteria Manual untuk Tugas 7

- Ubah jam sistem Windows maju/mundur: Service tetap menerima observasi baru dengan
  `monotonic_sequence` yang naik dan tidak membuat periode negatif.
- Putuskan pipe lalu reconnect: heartbeat kembali dihitung setelah `welcome`.
- Matikan Agen tanpa mematikan proses pipe: watchdog mendeteksi hang dan restart.
- Tinggalkan file JSON lebih lama dari retensi: Service menghapusnya sesuai konfigurasi
  tanpa menghapus file hari berjalan.

### Acceptance Cross-Cutting — Tugas 7


### Acceptance Criteria Otomatis — Tugas 8

27. Installer menulis log ke `%TEMP%\MonitoringKantor-Install.log` dan dapat
    dijalankan tanpa error pada Windows.
28. ACL `C:\ProgramData\MonitoringKantor\Data\` dan `%PROGRAMDATA%\MonitoringKantor\Logs\Service\`
    hanya memberi akses ke `SYSTEM` dan `Administrators`.
29. Force-install ekstensi browser tercatat di policy registry Chrome/Edge dan
    `policies.json` Firefox.
30. Uninstaller menghapus Service dan file instalasi tanpa menghapus data pengguna
    tanpa peringatan.

### Acceptance Criteria Manual untuk Tugas 8

- Instalasi dan uninstalasi berhasil pada PC Windows.
- Folder data/logs tidak bisa ditulis oleh user biasa.
- Ekstensi browser terpasang otomatis tanpa interaksi user.
- Service berjalan setelah instalasi tanpa konfigurasi manual.

DoD Tugas 8 butuh bukti runtime nyata, bukan hanya build/test hijau.
## 9. Di Luar Cakupan Milestone 2
## 8. Di Luar Cakupan Milestone 2

Named Pipe dan protokol pesan, native messaging nyata, Service lifecycle/session
API penuh, peluncuran/pengawasan Agen, installer dan ACL installer, auto-restart,
Remote Desktop/fast-user-switching, dan uji manual Windows.
retensi/rotasi file lama, proteksi perubahan jam monotonic, uji antivirus,
## 10. Definisi Selesai Milestone 2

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

## 10. Batas dan Definisi Selesai Milestone 4

Milestone 4 **tidak** mencakup:
- Named Pipe Agen → Service dan protokol pesan (Tugas 6).
- Pengamanan monotonic clock, heartbeat terstruktur, retensi/rotasi file (Tugas 7).
- Installer, ACL folder admin-only, force-install ekstensi (Tugas 8).
- Multi-user bersamaan / Fast User Switching / Remote Desktop session >1 (di luar cakupan).

### DoD Otomatis

- Semua test Milestone 2 & 3 tetap lulus; JSON v1/example tidak berubah.
- Test `SessionTracker`, `AgentLauncher`, `AgentWatchdog`, `MonitorWorker`
  integration (fake deps) lulus.
- Build/test Debug dan Release lulus lokal dan CI Windows pada cabang
  `feature/milestone-4-service`.

### DoD Manual pada PC Windows (Wajib)

- Install service via `sc create MonitoringKantorService binPath= "...\MonitorService.exe"`
  `start= auto obj= LocalSystem` lalu `sc start`.
- Login user: Agent terlaunch di sesi user (cek Task Manager / Process Explorer).
- Logoff user: Agent dihentikan dengan bersih (tidak orphan).
- Lock/unlock: Agent tetap hidup, watchdog tidak restart keliru.
- Kill Agent proses: watchdog mendeteksi dan restart dalam backoff window.
- Restart Service: Agent terhenti lalu terlaunch kembali saat user login.
- EventLog/Service log: lifecycle event terekam tanpa URL/title.
- Tidak ada penulisan JSON produksi (masih Tugas 6).

Implementasi tidak dianggap memenuhi DoD Tugas 4/5 sampai uji manual di atas
selesai dan ditandai passed. CI remote hijau setelah push yang disetujui adalah
prasyarat tetapi bukan pengganti uji manual.

### Installer, ACL, dan Force-Install Ekstensi — Tugas 8

- **FR-53** Installer menggunakan WiX Toolset v4 untuk paket MSI/bundle instalasi.
  Lokasi instalasi default adalah `C:\\Program Files\\MonitoringKantor\\`. Urutan
  instalasi: validasi prerequisites → buat folder instalasi → salin aplikasi →
  daftarkan Service → terapkan ACL folder data/logs → daftarkan native host dan
  policy force-install ekstensi → jalankan Service. Installer menulis log ke
  `%TEMP%\\MonitoringKantor-Install.log`.
- **FR-54** Service didaftarkan melalui `sc create` dengan akun `LocalSystem`,
  `start= auto`, `errorcontrol= severe`. Recovery dikonfigurasi melalui
  `sc failure`: reset counter setiap 1 hari, aksi restart setelah 1 menit.
  Uninstaller menjalankan `sc stop`, `sc delete`, lalu menghapus Service.
- **FR-55** ACL folder produksi `C:\\ProgramData\\MonitoringKantor\\Data\\`
  dan folder log `%PROGRAMDATA%\\MonitoringKantor\\Logs\\Service\\` dibuat
  oleh installer dengan inheritance dimatikan; akses penuh hanya diberikan
  kepada `SYSTEM` dan `Administrators`. User biasa ditolak menulis ke folder
  tersebut.
- **FR-56** Chrome/Edge force-install menggunakan policy registry
  `ExtensionInstallForcelist` dengan format `"<extension_id>;<update_url>"`.
  Installer menetapkan ID ekstensi resmi dan update URL resmi; browser kemudian
  memperbarui ekstensi secara otomatis melalui mekanisme update-nya sendiri.
- **FR-57** Firefox force-install menggunakan file
  `C:\\Program Files\\Mozilla Firefox\\distribution\\policies.json` dengan
  `ExtensionSettings` yang memaksa instalasi ID ekstensi resmi. Folder
  `distribution` berada di sebelah executable Firefox; bukan folder
  "Mozilla Policies".
- **FR-58** Uninstaller menghapus Service, file instalasi, policy/registry
  force-install, dan native host registration. Uninstaller **mempertahankan**
  `%PROGRAMDATA%\\MonitoringKantor\\Data\\` dan log untuk audit. Jika ada file
  JSON hari berjalan, uninstaller memberikan peringatan dan tidak menghapus data
  pengguna.

## 8. Di Luar Cakupan Milestone 2

Named Pipe dan protokol pesan, native messaging nyata, Service lifecycle/session
API penuh, peluncuran/pengawasan Agen, installer dan ACL installer, auto-restart,
Remote Desktop/fast-user-switching, dan uji manual Windows. Retensi/rotasi file
lama, proteksi perubahan jam monotonic, uji antivirus, force-install ekstensi
browser, registrasi produksi installer, dan Tugas 9.

## 9. Batas dan Definisi Selesai Milestone 3

