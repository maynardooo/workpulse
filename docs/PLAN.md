# PLAN — Milestone 4: Service (Tugas 4/5)

## 1. Tujuan dan Status

Membangun Windows Service penuh di Session 0 (SYSTEM) yang:
- Mengelola lifecycle service (start/stop/pause/continue, shutdown, recovery).
- Mendengarkan event sesi Windows (logon/logoff/lock/unlock/remote connect/disconnect)
  via `OnSessionChange` untuk mengetahui kapan pengguna interaktif login/keluar.
- Meluncurkan `MonitorAgent` di sesi pengguna yang login (user session) menggunakan
  `CreateProcessAsUser` / `WTSQueryUserToken` dengan token sesi yang benar.
- Mengawasi (watchdog) proses Agen: heartbeat/Named Pipe liveness, restart otomatis
  bila Agen hang/crash, backoff restart, dan batas percobaan.
- Menyediakan Session API internal untuk koordinasi state (siapa user aktif, SID,
  session ID, desktop interaktif).

**Catatan batas:** Milestone 4 **tidak** mencakup:
- Named Pipe Agen → Service dan protokol pesan (Tugas 6).
- Pengamanan monotonic clock, heartbeat terstruktur, retensi/rotasi file (Tugas 7).
- Installer, ACL folder admin-only, force-install ekstensi (Tugas 8).
- Multi-user bersamaan / Fast User Switching / Remote Desktop session >1 (di luar cakupan).

Cabang dibuat dari `feature/milestone-3-browser-extension` (HEAD = `34ccb1e`).
Dokumen acuan: `docs/SRS.md`, `docs/ARCHITECTURE.md`, `docs/JSON-SCHEMA.md`,
`docs/BROWSER-IPC.md`, serta Rencana & Eksekusi bagian Tugas 4 dan 5.

## 2. Keputusan Desain

- **Service type:** `Microsoft.Extensions.Hosting.WindowsServices` (Worker Service),
  dijalankan sebagai `LocalSystem` (SYSTEM) di Session 0.
- **Session tracking:** `WTSRegisterSessionNotification` / `OnSessionChange` dari
  `ServiceBase` atau P/Invoke `WTSAPI32` untuk event `WTS_SESSION_LOGON`,
  `WTS_SESSION_LOGOFF`, `WTS_SESSION_LOCK`, `WTS_SESSION_UNLOCK`,
  `WTS_SESSION_REMOTE_CONTROL`, `WTS_CONSOLE_CONNECT`, `WTS_CONSOLE_DISCONNECT`.
  Hanya console session (Session 1+) yang relevan; Session 0 diabaikan.
- **Agent launch:** `CreateProcessAsUser` dengan token dari `WTSQueryUserToken`
  (session ID pengguna yang login). Environment block dibangun via
  `CreateEnvironmentBlock`/`DestroyEnvironmentBlock`. Working directory:
  folder instalasi Agen (diberikan via konfigurasi Service). Command line:
  `MonitorAgent.exe` tanpa argumen debug (Release). Argumen `--agent-id <SID>`
  opsional untuk korelasi log.
- **Watchdog/heartbeat:** Agen membuka Named Pipe server per-SID (sudah ada Milestone 3:
  `MonitoringKantor.Browser.<SID>`). Service **tidak** terhubung ke pipe ini pada M4.
  Watchdog M4 memakai **process liveness** (`Process.HasExited`, `WaitForExit`),
  dan **WMI/EventLog** untuk deteksi crash. Heartbeat terstruktur (named pipe ping,
  monotonic sequence) ditunda ke Tugas 6/7.
- **Restart policy:** Exponential backoff (mis. 5s, 10s, 20s, 40s, max 5 menit),
  max 5 restart per jam. Jika melebihi, Service berhenti mencoba dan catat error
  kritis; operator intervensi manual. Restart counter direset per jam.
- **Configuration:** `appsettings.json` (atau `MonitorService.json`) di folder instalasi
  Service berisi: `AgentExePath`, `AgentWorkingDir`, `RestartPolicy` (baseDelay,
  maxDelay, maxAttemptsPerHour), `SessionPollIntervalSeconds` (default 30s untuk
  enumerasi sesi aktif via `WTSEnumerateSessions` sebagai fallback).
- **Logging:** `Microsoft.Extensions.Logging` ke EventLog (Windows) + file rotating
  di `%PROGRAMDATA%\MonitoringKantor\Logs\Service\` (folder dibuat Service,
  ACL tidak diatur M4). Log tidak memuat URL/title; hanya diagnostik lifecycle.
  File logging memakai **Serilog** (Serilog.Sinks.File, Serilog.Sinks.EventLog,
  Serilog.Extensions.Hosting).
- **Graceful shutdown:** `CancellationToken` dari `IHostApplicationLifetime`;
  Service mengirim `CTRL_SHUTDOWN_EVENT` ke proses Agen (via `GenerateConsoleCtrlEvent`
  atau `TerminateProcess` sebagai last resort), menunggu max 10 detik lalu keluar.
- **Unit test:** xUnit untuk `SessionTracker`, `AgentLauncher`, `AgentWatchdog`,
  `ServiceLifecycle` dengan fake `IWtsApi`, `IProcessManager`, `IClock`.
  Test tidak memerlukan desktop interaktif CI.

## 3. Perubahan Berkas/Proyek Setelah Disetujui

### Baru

- `src/MonitorService/Session/`: `ISessionTracker`, `SessionTracker` (wrapper WTSAPI),
  `SessionInfo` (SID, username, sessionId, state), `SessionChangeEventArgs`.
- `src/MonitorService/Agent/`: `IAgentLauncher`, `AgentLauncher` (CreateProcessAsUser),
  `IAgentWatchdog`, `AgentWatchdog` (process liveness, restart policy),
  `AgentProcessInfo` (PID, SID, startTime, restartCount, lastHeartbeat).
- `src/MonitorService/Configuration/`: `ServiceOptions`, `AgentLaunchOptions`,
  `RestartPolicyOptions`, `WatchdogOptions`.
- `src/MonitorService/MonitorWorker.cs`: implementasi loop utama service.
- `tests/MonitorService.Tests/`: test unit untuk SessionTracker, AgentLauncher,
  AgentWatchdog, ServiceLifecycle dengan fake dependencies.

### Diubah

- `monitoring-kantor.sln`: pastikan proyek test Service terhubung.
- `src/MonitorService/MonitorService.csproj`: tambahkan referensi ke
  `MonitoringKantor.Core` (sudah ada), `Microsoft.Extensions.Options`,
  `Microsoft.Extensions.Logging.EventLog` (opsional),
  **`Serilog`**, **`Serilog.Sinks.File`**, **`Serilog.Sinks.EventLog`**, **`Serilog.Extensions.Hosting`**.
- `src/MonitorService/Program.cs`: registrasi DI untuk SessionTracker,
  AgentLauncher, AgentWatchdog, Options, HostedService, **Serilog**.
- `.github/workflows/ci.yml`: tambahkan trigger cabang `feature/milestone-4-service`
  dan job build/test Windows matrix Debug/Release.
- `README.md`/`CATATAN.md`: petunjuk build/uji Milestone 4.

## 4. CI Wajib

Tambahkan push trigger `feature/milestone-4-service` dan pertahankan PR ke `main`.
Job .NET memakai matrix Debug/Release pada `windows-latest`:

```powershell
dotnet restore
dotnet build --no-restore --configuration ${{ matrix.configuration }}
dotnet test --no-build --configuration ${{ matrix.configuration }}
```

CI hanya menjadi hijau setelah push yang disetujui; tahap desain tidak push.

## 5. Tugas 6 — Named Pipe Agent → Service + Protokol Pesan

### 5.1 Tujuan dan Batas

Tugas 6 menghubungkan `MonitorAgent` dengan `MonitorService` melalui Named Pipe lokal,
menggantikan mode debug penulisan Agen. JSON v1 tidak berubah; Service tetap penulis
file laporan. Tugas 7 dan 8 tidak termasuk desain ini.

### 5.2 Named Pipe Transport

- **Nama pipe:** `MonitoringKantor.Agent.<SID>` (per-SID), dibuat oleh Service di Session 0.
- **Arah komunikasi:**
  - Agen → Service: kirim observasi (`observation`).
  - Service → Agen: kirim `ack` atau `error`.
- **Server vs client:** Service adalah pipe server; Agen adalah pipe client per SID.
- **Keamanan/ACL:** pipe dibatasi ke identitas Agen spesifik untuk SID itu dan `SYSTEM`;
  tidak menggunakan `Everyone` atau longgar.
- **Reconnect:** Agen menggunakan backoff eksponensial; jika pipe putus, Agen reconnect
  dan mengirim ulang `hello` untuk handshake ulang.

### 5.3 Protokol Pesan

- **Format pesan:** JSON v1 sesuai `docs/JSON-SCHEMA.md` untuk `AgentObservation`; tidak menambah field skema laporan harian.
- **Framing:** length-prefix 4 byte little-endian, lalu payload UTF-8 JSON. Batas 1 MiB per pesan, konsisten dengan `docs/BROWSER-IPC.md` §3.
- **Tipe pesan:** `hello`, `welcome`, `observation`, `ack`, `error`.
- **Handshake awal:**

```json
{
  "protocol_version": 1,
  "type": "hello",
  "session_id": "01HF7Y2N6M2B6Y4D2Z7R4M5N8P",
  "sent_at": "2026-12-19T10:15:30.123Z"
}
```

Service menjawab dengan `welcome` yang berisi `protocol_version`, `type: "welcome"`,
dan `session_id`. Seluruh handshake tetap menggunakan pola JSON v1 yang sama
(ada `protocol_version` dan `type`).

### 5.4 Trust Boundary

- Service adalah satu-satunya validator: parsing JSON, reject field tidak dikenali, menentukan path output, dan memutuskan koneksi jika Agen mengirim path/argumen tidak valid.
- Service tidak mempercayai nama file, path, atau ACL yang datang dari Agen.
- Log hanya diagnostik trust-boundary/pipe lifecycle; tidak memuat URL/title.

### 5.5 Integrasi Service

- `MonitorWorker` menerima `observation` dan meneruskan ke `DailyReportStore`.
- Service mendukung banyak pipe bersamaan (satu per SID).
- Jika pipe putus, watchdog menandai sesi; Agen reconnect dengan backoff.
- Reconnect backoff menggunakan `RestartPolicyOptions` yang sudah ada
  (`BaseDelaySeconds`, `MaxDelaySeconds`, `MaxAttemptsPerHour`).

### 5.6 Langkah Implementasi Setelah Persetujuan

1. Pengguna mengubah Reasoning Effort ke **Medium**.
2. Tambahkan modul IPC: `PipeServer`, `PipeClient`, `MessageProtocol`, `AgentObservationReader`
   di `src/MonitorService/IPC/` dan `src/MonitorAgent/IPC/`.
3. Integrasi `MonitorWorker` untuk menerima observasi dan meneruskan ke store.
4. Tambahkan unit test framing, handshake, trust-boundary rejection, multi-pipe, reconnect,
   cancellation, dan integrasi fake.
5. Jalankan `dotnet build` dan `dotnet test` Debug/Release; verifikasi JSON v1 tidak berubah.
6. Commit dengan Conventional Commit (`docs: add Tugas 6 Named Pipe design` telah dibuat
   di tahap desain; implementasi menggunakan `feat:`, `test:`). Jangan push tanpa persetujuan.

## 6. Langkah Implementasi Setelah Persetujuan

1. Pastikan cabang tetap dari `feature/milestone-4-service` + commit dokumentasi dan working tree bersih.
2. Tambahkan folder `Session/`, `Agent/`, `Configuration/` di `src/MonitorService/`.
   Implementasikan interface `ISessionTracker`, `IAgentLauncher`, `IAgentWatchdog`
   dan unit test dengan fake/mock **sebelum** adapter Windows nyata.
3. Implementasikan `SessionTracker` dengan P/Invoke `WTSAPI32.dll`:
   `WTSRegisterSessionNotification`, `WTSUnRegisterSessionNotification`,
   `WTSQueryUserToken`, `WTSEnumerateSessions`, `WTSFreeMemory`, `WTSGetActiveConsoleSessionId`.
   Handle `WM_WTSSESSION_CHANGE` via **hidden window di dedicated STA thread dengan message loop**
   (bukan `ServiceBase.OnSessionChange`, karena Worker Service tidak mewarisi `ServiceBase`).
   Test dengan fake WTS API: logon/logoff/lock/unlock sequence, multiple sessions.
4. Implementasikan `AgentLauncher`: `CreateProcessAsUser`, `CreateEnvironmentBlock`,
   `DestroyEnvironmentBlock`, `SetTokenInformation` (integrity level Medium),
   command line construction, working directory. **Flag `dwCreationFlags` wajib:**
   `CREATE_UNICODE_ENVIRONMENT | CREATE_NO_WINDOW | CREATE_NEW_PROCESS_GROUP`
   (tanpa `DETACHED_PROCESS` agar `GenerateConsoleCtrlEvent` berfungsi).
   **Desktop wajib:** `WinSta0\Default` via `PROC_THREAD_ATTRIBUTE_DESKTOP` di `STARTUPINFOEX`.
   Test dengan fake process manager.
5. Implementasikan `AgentWatchdog`: monitor `Process` list by PID, restart dengan
   exponential backoff, max attempts per hour, cancellation token support.
   `RequestStop` memakai `GenerateConsoleCtrlEvent(CTRL_SHUTDOWN_EVENT, pid)` (membutuhkan
   `CREATE_NEW_PROCESS_GROUP` saat launch). Test dengan fake clock/process: crash, hang,
   normal exit, restart limit.
6. Implementasikan `MonitorWorker.ExecuteAsync`: loop utama yang
   - Inisialisasi SessionTracker, enumerate sesi aktif saat startup.
   - Pada `SessionChange` logon: launch Agent untuk SID tersebut.
   - Pada `SessionChange` logoff/lock: signal Agent shutdown (polite), track.
   - Periodik (mis. 30s): enumerasi sesi console aktif, cocokkan dengan Agent yg hidup.
   - Watchdog check: untuk setiap Agent terdaftar, cek liveness, restart jika perlu.
   - Shutdown: hentikan semua Agent, cleanup, flush log.
7. Tambahkan `appsettings.json` template dan binding Options. Konfigurasi Serilog
   di section `Serilog` (bukan `Logging.File` custom).
8. Tambahkan CI trigger cabang, perbarui README/CATATAN.
   Jalankan `dotnet build` dan `dotnet test` Debug/Release lokal.
9. Commit tiap langkah logis dengan Conventional Commits (`feat:`, `test:`, `refactor:`).
   Jangan push tanpa persetujuan. Setelah push disetujui, periksa semua job CI hingga hijau.
10. Sediakan checklist uji Service Windows (install via `sc create`, start/stop,
    login/logoff user, lock/unlock, crash Agent, restart Service) dan hentikan
    milestone untuk verifikasi manusia. DoD Tugas 4/5 butuh bukti runtime nyata.

## 6. Verifikasi dan Definisi Selesai

### Otomatis

- Semua test Milestone 2 & 3 tetap lulus; JSON v1/example tidak berubah.
- Test `SessionTracker`: event logon/logoff/lock/unlock sequence, multiple sessions,
  console session detection, cleanup on stop, reconnection handling.
- Test `AgentLauncher`: launch dengan token benar, environment block, working dir,
  command line, failure cases (token invalid, exe not found, access denied).
- Test `AgentWatchdog`: process exit detection, restart backoff, max attempts/hour,
  graceful shutdown wait, cancellation token honored.
- Test `MonitorWorker` integration (fake deps): startup enumerate, logon→launch,
  logoff→stop, lock→suspend, unlock→resume, watchdog restart, shutdown sequence.
- Build/test Debug dan Release lulus lokal dan CI Windows.

### Manual pada PC Windows (wajib untuk DoD Tugas 4/5)

- Install service via `sc create MonitoringKantorService binPath= "...\MonitorService.exe"`
  `start= auto obj= LocalSystem` lalu `sc start`.
- Login user: Agent terlaunch di sesi user (cek Task Manager / Process Explorer).
- Logoff user: Agent dihentikan dengan bersih (tidak orphan).
- Lock/unlock: Agent tetap hidup, watchdog tidak restart keliru.
- Kill Agent proses: watchdog mendeteksi dan restart dalam backoff window.
- Restart Service: Agent terhenti lalu terlaunch kembali saat user login.
- EventLog/Service log: lifecycle event terekam tanpa URL/title.
- Tidak ada penulisan JSON produksi (masih Tugas 6).

Uji manual tidak mencakup Named Pipe Agen→Service, monotonic clock, retensi,
installer/ACL, force-install ekstensi.

## 7. Tugas 7 — Heartbeat, Retensi/Rotasi, dan Pengamanan Jam Monotonic

### 7.1 Tujuan dan Batas

Tugas 7 menambahkan mekanisme:

- Heartbeat terstruktur Agen → Service untuk mendeteksi Agen hang vs Agen mati.
- Pengamanan urutan observasi terhadap perubahan jam sistem (monotonic sequence).
- Retensi dan penghapusan file JSON lama di `C:\ProgramData\MonitoringKantor\Data\`.

JSON v1 tidak berubah. Tugas 8 dan Tugas 9 **dikeluarkan** dari desain ini.

### 7.2 Monotonic Clock

- Agen menyertakan dua indikator waktu pada setiap pesan pipe:
  - `sent_at`: ISO 8601 timestamp lokal saat pengambilan sample, tetap cocok dengan
    field waktu di observasi.
  - `monotonic_sequence`: bilangan bulat berurutan monotonik yang naik setiap pesan
    dari Agen untuk SID yang sama selama koneksi hidup.
- Service memakai `monotonic_sequence` sebagai sumber kepercayaan untuk urutan event,
  bukan murni `sent_at`. Tujuan utamanya melindungi catatan dari:
  - perubahan jam sistem mundur,
  - DST atau NTP adjust,
  - penundaan pengiriman pipe.
- Aturan penerimaan Service:
  - `monotonic_sequence` lebih tinggi dari sebelumnya: diterima, urutan diperbarui.
  - `monotonic_sequence` sama dengan sebelumnya: diabaikan sebagai duplikat.
  - `monotonic_sequence` lebih rendah dari sebelumnya: ditolak dengan log konteks.
  - `sent_at` mundur masih bisa diterima selama `monotonic_sequence` naik, tetapi
    periodenya dihitung berdasar urutan event, bukan interval timestamp jam.
- Rollover hari tetap memakai boundary hari lokal dari `sent_at`. Jika jam melompat,
  Service tetap memotong periode tepat pada midnight lokal dari observasi baru, tetapi
  tidak membuat periode negatif/nol karena urutan event tetap konsisten.
- MonitorWorker/AgentObservationStore tidak mengganti strategi agregasi yang ada;
    mereka hanya menolak pesan yang melanggar urutan monotonic sebelum masuk
    `MonitoringCoordinator`.

### 7.3 Heartbeat Terstruktur

- Tambah tipe pesan pipe: `heartbeat`.
- Format heartbeat:

```json
{
  "protocol_version": 1,
  "type": "heartbeat",
  "session_id": "01HF7Y2N6M2B6Y4D2Z7R4M5N8P",
  "monotonic_sequence": 42,
  "sent_at": "2026-12-19T10:15:30+07:00"
}
```

- Heartbeat **tidak membawa** URL, title, dokumen, atau data aktivitas.
- Interval heartbeat dikonfigurasi di Service dan diinformasikan ke Agen dalam `welcome`
  atau melalui konfigurasi Agen; default wajar berada di bawah timeout watchdog.
- Service menjawab `heartbeat_ack` sebagai respon, agar Agen tahu koneksi masih hidup.
- Service mendeteksi kondisi Agen:
  - **Hang:** pipe masih terhubung, tetapi tidak ada heartbeat dalam `heartbeat_timeout_seconds`.
  - **Mati:** pipe terputus atau tidak ada respons selama `heartbeat_timeout_seconds`
    dan watchdog juga gagal mendapatkan liveness proses.
- Deteksi hang memicu restart policy yang sama dengan proses Agen mati, menggunakan
  `RestartPolicyOptions` yang sudah ada.
- `AgentWatchdog` menambahkan state heartbeat: `last_heartbeat_at`, `missed_heartbeats`,
  `heartbeat_timeout_seconds`. Watchdog masih memakai `IAgentLauncher.IsProcessAlive`
  sebagai sumber truth tambahan.

### 7.4 Retensi dan Rotasi File

- File JSON produksi tetap di `C:\ProgramData\MonitoringKantor\Data\`.
- Kebijakan retensi berbasis umur file, dihitung dari tanggal `YYYY-MM-DD` pada nama file:
  - `retention_days` default **365 hari**.
  - File yang lebih tua dari `retention_days` dihapus oleh Service.
- Penghapusan dilakukan oleh Service sebagai mekanisme admin-only; Agen tidak berhubungan
  dengan retensi.
- Rotasi berbasis ukuran **tidak diaktifkan secara default**. Jika nanti diperlukan,
    batas `max_file_bytes` opsional dapat ditambahkan, tetapi untuk JSON v1 harian
    retensi by age sudah cukup.
- Operasi retensi aman terhadap concurrency: menggunakan `SemaphoreSlim` penulisan
    yang sudah ada dan daftar file dihitung dari direktori data, bukan cache global.
- Log retensi hanya mencatat jumlah file yang dihapus, path, dan tanggal retensi;
    tidak memuat data pengguna.

### 7.5 Integrasi dengan Komponen yang Sudah Ada

- `MonitorWorker` menerima `heartbeat` dari `AgentPipeServer` dan meneruskannya ke
  `IAgentObservationStore` atau handler heartbeat khusus untuk memperbarui state
  watchdog.
- `AgentWatchdog` menambah pengecekan heartbeat timeout pada `CheckAndRestartAsync`,
    selain `IsProcessAlive`.
- `AgentObservationStore` tetap menjadi gateway observasi ke `MonitoringCoordinator`
    dan `IDailyReportStore`; heartbeat tidak menulis laporan.
- Named Pipe Tugas 6 diperluas menerima tipe pesan baru tanpa mengubah framing
  length-prefix 4 byte little-endian, batas 1 MiB, atau format JSON v1.
- `ServiceOptions` bertambah section `Heartbeat` dan `Retention` untuk konfigurasi.
- `DailyReportWriter` dan skema JSON v1 tidak berubah; hanya penambahan mekanisme
  retensi file di Service.

### 7.6 Konfigurasi Baru

```json
{
  "Heartbeat": {
    "IntervalSeconds": 15,
    "TimeoutSeconds": 45
  },
  "Retention": {
    "RetentionDays": 365,
    "Enabled": true
  }
}
```

### 7.7 Langkah Implementasi Setelah Persetujuan

1. Tambah tipe pesan `heartbeat` dan `heartbeat_ack` pada `AgentProtocolSerializer`
   tanpa mengubah framing.
2. Tambah `MonotonicSequenceValidator` atau ekivalen untuk menolak pesan
   `observation` yang melanggar urutan monotonic per SID sebelum masuk store.
3. Perluas `AgentWatchdog` dengan state heartbeat dan timeout detection.
4. Tambah `ReportRetentionService` atau policy di `MonitorWorker` untuk penghapusan
   file JSON lama berbasis nama tanggal.
5. Tambah unit test: monotonic validator, heartbeat handling, retention by age,
   watchdog hang detection, dan integrasi fake pipe.
6. Jalankan `dotnet build` dan `dotnet test` Debug/Release; pastikan JSON v1 tetap
   tidak berubah.
7. Commit dengan Conventional Commit `docs:` untuk desain, kemudian implementasi
   dengan `feat:`/`test:`. Jangan push tanpa persetujuan.

### 7.8 Risiko dan Mitigasi

- **Jam sistem melompat:** validator monotonic menggunakan urutan pesan, sehingga
  catatan tetap konsisten walau `sent_at` melompat mundur atau maju.
- **Heartbeat loss sementara:** timeout digunakan, bukan satu missed heartbeat.
- **Retensi menghapus file yang masih dibaca:** Service mengenali file `YYYY-MM-DD.json`
  yang sedang ditulis sebagai file hari berjalan dan menunda penghapusan sampai hari
  berikutnya atau file terkunci.
- **Tugas 7 bercampur Tugas 8:** review desain harus menolak perubahan ACL,
  installer, force-install ekstensi, atau penambahan field JSON v1.

## 8. Tugas 8 — Installer, ACL Folder Admin-Only, dan Force-Install Ekstensi

### 8.1 Tujuan dan Batas

Tugas 8 menambahkan paket instalasi dan kebijakan deployment untuk:
- Instalasi MonitorService, MonitorAgent, dan ekstensi browser.
- ACL folder admin-only untuk data produksi.
- Force-install ekstensi browser tanpa interaksi user.

JSON v1 tidak berubah. Tugas 9 **dikeluarkan** dari desain ini.

### 8.2 Installer dan Lokasi Instalasi

- **Teknologi:** WiX Toolset v4 untuk MSI bundling.
- **Bundle includes:**
  - `MonitorService.exe`
  - `MonitorAgent.exe`
  - `MonitorAgent.NativeHost.exe`
  - Ekstensi browser untuk Chrome/Edge/Firefox
  - Template `appsettings.json`
- **Lokasi instalasi default:** `C:\Program Files\MonitoringKantor\`.
- **Urutan instalasi:**
  1. Validasi prerequisites.
  2. Buat folder instalasi.
  3. Salin file aplikasi dan ekstensi.
  4. Daftarkan Service.
  5. Terapkan ACL folder admin-only.
  6. Daftarkan native host dan policy force-install ekstensi.
  7. Jalankan Service.
- **Logging installer:** `%TEMP%\MonitoringKantor-Install.log`.

### 8.3 Service Registration

- Daftarkan Service menggunakan `sc create` via custom action WiX.
- **Akun:** `LocalSystem`.
- **Start type:** `auto`.
- **Error control:** `severe`.
- **Recovery** (`sc failure`):
  - Reset counter: 1 hari.
  - Aksi: restart setelah 1 menit.
- **Uninstaller:**
  - Stop Service.
  - Hapus Service (`sc delete`).
  - Hapus file instalasi.

### 8.4 ACL Folder Admin-Only

- **Folder produksi:** `C:\ProgramData\MonitoringKantor\Data\`.
- **Installer:**
  - Matikan inheritance.
  - Beri akses penuh hanya ke `SYSTEM` dan `Administrators`.
- **Folder log:** `%PROGRAMDATA%\MonitoringKantor\Logs\Service\` dengan ACL yang sama.
- Jika user biasa mencoba menulis ke folder data/logs → akses ditolak.
- Service berjalan sebagai `SYSTEM` sehingga tetap bisa menulis.

### 8.5 Force-Install Ekstensi Browser

- **Chrome/Edge:** gunakan `ExtensionInstallForcelist` policy registry dengan ID ekstensi resmi dan update URL.
- **Firefox:** gunakan `policies.json` di `C:\Program Files\Mozilla Firefox\distribution\policies.json` (folder `distribution` di sebelah executable Firefox, bukan folder "Mozilla Policies") dengan `ExtensionSettings` yang memaksa instalasi ID resmi.
- **Manifest produksi:** terpisah per browser di `src/Extension/manifest-{browser}.json` dengan ID resmi, path native host absolut, dan permissions minimum.

### 8.6 Uninstaller

- Hapus policy/registry force-install.
- Hapus native host registration.
- Stop + delete Service.
- Hapus file instalasi.
- **Opsi:**
  - Pertahankan `%PROGRAMDATA%\MonitoringKantor\Data\` dan logs untuk audit.
  - Hapus data pengguna jika tidak ada file JSON hari berjalan; beri peringatan jika ada.

### 8.7 Integrasi dengan Komponen yang Sudah Ada

- Installer hanya menambah metadata deployment dan ACL.
- Tidak mengubah logika Service/Agen yang sudah ada.
- JSON v1 tidak diubah.

### 8.8 Langkah Implementasi Setelah Persetujuan

1. Tambah proyek WiX v4 bundle.
2. Catatan build: `src/Installer.Wix` hanya dapat di-build di **Windows** dengan **WiX Toolset v4** terinstal. Jangan masukkan proyek ini ke `monitoring-kantor.sln` agar build Linux tetap hijau. Build MSI dilakukan terpisah di mesin Windows setelah source WiX disetujui.
3. Implementasi custom action untuk Service registration/unregistration, ACL folder data/logs, registry policy Chrome/Edge, dan file `policies.json` Firefox.
3. Tambah unit test untuk ACL dan deployment metadata.
4. Jalankan `dotnet build` dan `dotnet test` Debug/Release.
5. Commit dengan Conventional Commit `feat:` untuk installer.
6. Jangan push tanpa persetujuan.

### 8.9 Risiko dan Mitigasi

- **Installation gagal:** logging ke `%TEMP%\MonitoringKantor-Install.log` untuk forensic.
- **ACL tidak diterapkan:** validasi via unit test dan manual pada PC Windows.
 - **Build Linux:** proyek WiX tetap berdiri sendiri di `src/Installer.Wix`; tidak ditambahkan ke solution utama agar `dotnet build` di Linux tidak terganggu.

### 8.10 Batas Tugas 8 dan Kaitan Tugas 9

- Tugas 8 **tidak** mencakup pengujian manusia akhir (Tugas 9).
- JSON v1 tidak diubah.
- Tidak mengubah logika Service/Agen yang sudah ada.
- Distribusi melalui server/dashboard/sync multi-PC, domain join/AD, atau
  enterprise group policy deployment berada di luar cakupan.

### 8.11 Mekanisme Update URL Force-Install Chrome/Edge

Chrome/Edge force-install menggunakan `ExtensionInstallForcelist` policy.
Installer menulis registry dengan **ID ekstensi resmi** dan **update URL**:

```text
Registry path: HKLM\\Software\\Policies\\Google\\Chrome\\ExtensionInstallForcelist
Registry path: HKLM\\Software\\Policies\\Microsoft\\Edge\\ExtensionInstallForcelist

Value: 1 = "<extension_id>;<update_url>"
```

- `extension_id`: ID ekstensi yang ditetapkan di manifest produksi.
- `update_url`: URL update resmi ekstensi (mis. `https://clients2.google.com/service/update2/crx`).
- Chrome/Edge memeriksa URL ini untuk memperbarui ekstensi secara otomatis;
  installer hanya menetapkan kebijakan awal.
- Jika update_url berubah di masa depan, perubahan harus didistribusikan
  melalui policy yang sama; installer tidak memperbarui URL setelah instalasi.

### 8.12 Konfirmasi Path Firefox policies.json

Path `policies.json` Firefox adalah:

```text
C:\\Program Files\\Mozilla Firefox\\distribution\\policies.json
```

Catatan penting:
- Folder `distribution` berada di **samping executable Firefox**, bukan di
  folder terpisah bernama "Mozilla Policies".
- Installer membuat folder `distribution` jika belum ada, lalu menulis
  `policies.json` dengan `ExtensionSettings` yang memaksa instalasi ID ekstensi
  resmi sesuai manifest produksi Firefox.
- Jika Firefox terinstal di path yang tidak standar, installer mengandalkan
  lokasi default; deteksi custom path berada di luar cakupan Tugas 8.
- **Force-install gagal:** verifikasi policy registry dan `policies.json` sesuai browser.
- **Data pengguna terhapus:** uninstaller memeriksa file JSON hari berjalan sebelum menghapus.

## 9. Risiko dan Mitigasi

- **CreateProcessAsUser gagal (Access Denied / Privilege Not Held):**
  Service berjalan sebagai SYSTEM sudah punya `SeAssignPrimaryTokenPrivilege`,
  `SeIncreaseQuotaPrivilege`. Pastikan `SetTokenInformation` integrity Medium.
  Log error detail (Win32 error code) dan jangan swallow exception.
- **Session 0 Isolation / UI suppression:** Agent **tidak** boleh UI. Pastikan
  `CREATE_NO_WINDOW` flag. Agent adalah console app non-UI (sudah benar).
- **Fast User Switching / Multiple Sessions:** M4 hanya support satu user console
  aktif. `WTSEnumerateSessions` filter `WTSActive` + `WTS_CONSOLE_CONNECT`.
  Multi-user dinyatakan out-of-scope; dokumentasikan keterbatasan.
- **Agent crash loop:** Backoff + max attempts/hour mencegah storm. Log setiap
  attempt. Alert ke EventLog saat limit tercapai.
- **Shutdown race:** Service stop menunggu Agent exit max 10s; paksa `TerminateProcess`
  jika perlu. `CancellationToken` dipakai di semua loop async.
- **Token leakage:** `WTSQueryUserToken` → `CloseHandle` wajib. `CreateEnvironmentBlock`
  → `DestroyEnvironmentBlock` wajib. `SafeHandle` wrapper untuk deterministic cleanup.
- **M4 bercampur Tugas 6/7/8:** Review diff harus menolak pipe Agen→Service,
  monotonic clock, retensi, installer, ACL, force-install.

## 10. Batas yang Tidak Dikerjakan

Named Pipe Agen → Service dan protokol pesan, pengamanan jam monotonic/heartbeat
terstruktur/retensi file, installer/ACL admin-only/force-install ekstensi,
multi-user simultan/Fast User Switching/Remote Desktop >1 session, zero data loss,
antivirus interference, domain join/AD, group policy deployment.

## 11. Git dan Persetujuan

Cabang Milestone 4 adalah `feature/milestone-4-service`, dibuat dari
`feature/milestone-3-browser-extension` (HEAD `34ccb1e`).
Tahap desain menghasilkan commit `docs:`. Implementasi kemudian disetujui
pengguna dan dikerjakan dengan Reasoning Effort **Medium**. Tidak ada push tanpa
persetujuan. Saat PR, merge Milestone 2 dan 3 lebih dahulu atau gunakan stacked PR;
retarget PR Milestone 4 ke `main` setelah Milestone 2 & 3 ter-merge.

