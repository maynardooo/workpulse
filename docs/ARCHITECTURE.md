# ARCHITECTURE — Aplikasi Monitoring Kantor

**Status:** Milestone 2 selesai pada `4676fda` dengan CI hijau. Milestone 3 selesai
di cabang `feature/milestone-3-browser-extension` (HEAD `34ccb1e`) dengan test
otomatis lokal lulus. Milestone 4 (Tugas 4/5) berada di tahap desain.

**Referensi:** `docs/SRS.md`, kontrak `docs/JSON-SCHEMA.md` v1,
`docs/BROWSER-IPC.md` untuk transport browser, dan `docs/PLAN.md` untuk rencana
Milestone 4.

## 1. Prinsip dan Batas Komponen

Solusi akhir tetap tiga komponen: Windows Service sebagai penjaga/penulis,
Agen pada sesi pegawai sebagai collector, dan ekstensi browser sebagai sumber URL
serta sinyal Meet. Core library memisahkan business logic dari API Windows.
Native host adalah adapter transport milik Agen, bukan komponen bisnis keempat.

```mermaid
graph TD
    E[Ekstensi browser<br/>Tugas 3] -->|native messaging persisten| H[MonitorAgent.NativeHost]
    H -->|named pipe CurrentUserOnly<br/>browser-host ke Agen| A[MonitorAgent]
    A -->|Named Pipe<br/>Tugas 6, di luar Milestone 3| S[MonitorService<br/>Session 0 / SYSTEM]
    A --> C[MonitoringKantor.Core]
    S --> C
    C --> W[DailyReportWriter]
    S --> D[C:\ProgramData\MonitoringKantor\Data]
    A -. hanya Debug opt-in, sementara .-> G[%LOCALAPPDATA%\MonitoringKantor\Debug]
    W -. dipakai Service pada integrasi Tugas 6 .-> D
```

Trust boundary berada antara proses pengguna (ekstensi/native host/Agen) dan
Service SYSTEM. Pesan pengguna tidak boleh memilih path output produksi. Core
tidak mengetahui Named Pipe, native messaging, WebRTC, Win32, registry, atau
identity pengguna. Pipe browser-host → Agen memakai identitas pengguna interaktif;
pipe Agen → Service pada Tugas 6 memiliki trust boundary dan desain tersendiri.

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
src/MonitoringKantor.Browser/       # usulan M3: DTO, framing, cache, validasi
src/MonitorAgent.NativeHost/       # usulan M3: stdin/stdout ↔ pipe client
src/MonitorAgent/                  # M3: pipe server + komposisi observasi
src/Extension/                     # M3: shared logic + varian browser + template
tests/MonitoringKantor.Core.Tests/
tests/MonitoringKantor.Browser.Tests/ # usulan M3
tests/MonitorAgent.Tests/
tests/Extension.Tests/             # usulan M3: node:test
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
- penerimaan URL dan Meet melalui native messaging Tugas 3, dipisahkan dari Win32
  dan dari domain Core.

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
membuktikan Release tetap dapat dibangun dan diuji tanpa mode tersebut. Pada
implementasi Milestone 3, trigger ditambah untuk `feature/milestone-3-browser-extension`
dan job terpisah menjalankan validasi ekstensi serta `node --test` dengan Node LTS.

## 12. Keputusan yang Ditunda

Protokol Named Pipe Agen → Service, Service lifecycle/session API penuh, peluncuran
dan heartbeat Agen, pengamanan jam monotonic, retensi file, ACL installer,
auto-restart, force-install/registrasi produksi ekstensi, serta uji manual Windows.
Desain native messaging browser-host → Agen ditetapkan pada bagian berikut dan telah
diimplementasikan; validasi runtime Windows tetap menunggu checklist Milestone 3.

## 13. Ekstensi Browser — Desain Milestone 3

Logic bersama menangani event tab/windows, native port, snapshot, sequence, session
storage, dan state Meet. Varian Chrome, Edge, dan Firefox hanya menyediakan manifest,
namespace API, identitas browser, serta manifest host yang sesuai. Edge tidak boleh
dilaporkan sebagai `chrome` hanya karena memakai API Chromium.

Background mengumpulkan full snapshot pada `tabs.onActivated`, `tabs.onUpdated`,
`tabs.onRemoved`, `windows.onFocusChanged`, startup/install, perubahan Meet, ping,
dan reconnect. `active_tab: null` serta array Meet kosong adalah state nyata yang
harus dikirim agar entri lama terhapus. Snapshot terakhir disimpan di
`storage.session`, dikoaleskan, dan tidak menjadi arsip permanen.

Native messaging memakai port persisten. Chrome/Edge minimum 111 dan Firefox 128
dipilih karena dukungan `content_scripts.world: MAIN`; native host menjaga resync
sehingga desain tidak bergantung pada timer background yang dapat ditunda.

## 14. Deteksi Streaming Meet

Observer MAIN world hanya berjalan pada top-level Meet dan membungkus akses
`RTCPeerConnection` tanpa mengubah isi media. State tracker membandingkan statistik
`outbound-rtp` setiap 5 detik: sampel pertama adalah baseline, counter yang naik
menandakan pengiriman, dan entri berusia lebih dari 20 detik dihapus. Counter reset,
peer connection baru/close, dan error tidak diwariskan sebagai rapat aktif.

Bridge isolated world memvalidasi pesan metadata dan meneruskannya ke background.
Tidak ada pembacaan DOM percakapan, SDP, identitas peserta, audio, atau video.
`tab.audible` tidak digunakan. Sinyal berarti browser mengirim byte/paket media,
bukan bukti penerimaan oleh remote. Detail protokol berada di `docs/BROWSER-IPC.md`.

## 15. Native Host, Pipe, dan Cache

`MonitoringKantor.Browser` adalah library platform-neutral untuk DTO, framing,
validasi, sequence, cache, dan elapsed-time freshness. `MonitorAgent.NativeHost`
adalah executable adapter stdin/stdout ↔ pipe. Agen memiliki pipe server per-SID
dengan `CurrentUserOnly` dan menerima beberapa client tanpa membuat collector baru.

Native host mengirim ping tiap 15 detik, meneruskan snapshot, dan melakukan bounded
backoff saat Agen tidak tersedia. Cache Agen mengosongkan state saat restart dan
menganggap snapshot kedaluwarsa setelah 45 detik. Framing maksimum 1 MiB; malformed
frame/JSON/field menghasilkan error berkonteks dan koneksi rusak ditutup. Stdout
hanya untuk frame, log tidak memuat URL/title, dan semua loop mendukung cancellation.
Receiver tersedia pada Agen Debug dan Release. Release dapat menerima serta
memvalidasi snapshot untuk acceptance transport, tetapi tetap tidak menulis laporan
atau dianggap sebagai jalur produksi selesai; komposisi pelaporan menunggu Tugas 6.

## 16. Komposisi Observasi dan Pengujian

`WindowsMonitoringCollector` tetap menjadi satu-satunya pembaca foreground/idle.
Komponen browser hanya memperkaya hasilnya: URL dipakai bila executable foreground
cocok dengan browser dan state segar; jika tidak, hasil kembali ke aktivitas Win32.
Meet segar mengecualikan idle dan menjadi activity meeting dengan URL tab Meet itu
sendiri. Prioritas Zoom → Meet → Capability Access Manager mencegah hitungan ganda
pada model satu activity per observasi. Timestamp tetap dari Agen.

Test library memakai stream dan elapsed clock palsu; test Agen memakai fake cache
serta adapter Windows. Test JavaScript memakai fake tabs, port, storage, dan RTC
stats melalui `node:test`. Test ini tidak menggantikan acceptance browser Windows
nyata. Multi-profile, incognito, fast-user-switching, zero data loss, registrasi
produksi, force-install, dan Agen → Service tetap di luar desain implementasi M3.

## 17. Windows Service — Arsitektur Milestone 4

### 17.1 Jenis Service dan Lifecycle

Service adalah **Worker Service** menggunakan `Microsoft.Extensions.Hosting.WindowsServices`,
dijalankan sebagai `LocalSystem` (SYSTEM) di **Session 0**. Lifecycle dikelola oleh
`IHost` / `IHostApplicationLifetime`:

- `StartAsync`: inisialisasi `SessionTracker`, enumerate sesi aktif saat startup,
  launch Agent untuk sesi yang sudah login.
- `StopAsync` (graceful shutdown): signal semua Agent via `CTRL_SHUTDOWN_EVENT`,
  wait max 10s, `TerminateProcess` last resort, flush Serilog, dispose resources.
- `Pause/Continue`: tidak dipakai M4; recovery via `sc failure` (configured installer T8).

### 17.2 Session Tracking

Session tracking memakai **P/Invoke `WTSAPI32.dll`** dibungkus di `ISessionTracker`:

| Fungsi Win32 | Tujuan |
|--------------|--------|
| `WTSRegisterSessionNotification` / `WTSUnRegisterSessionNotification` | Daftar/hapus notifikasi sesi via hidden window |
| `WTSQueryUserToken(sessionId)` | Dapatkan token user untuk `CreateProcessAsUser` |
| `WTSEnumerateSessions` | Fallback enumerasi sesi console aktif (poll 30s default) |
| `WTSFreeMemory` | Bebaskan memori hasil `WTSEnumerateSessions` |
| `WTSGetActiveConsoleSessionId` | Cepat dapatkan session ID console aktif |

**Event handling:** Karena Worker Service **tidak mewarisi `ServiceBase`**, event
`WM_WTSSESSION_CHANGE` ditangani oleh **hidden window pada dedicated STA thread
dengan message loop** (bukan `OnSessionChange`). Event yang diproses (hanya console
session, Session 1+):

- `WTS_SESSION_LOGON` → launch Agent untuk SID tersebut
- `WTS_SESSION_LOGOFF` / `WTS_SESSION_LOCK` → signal shutdown polite ke Agent
- `WTS_SESSION_UNLOCK` / `WTS_CONSOLE_CONNECT` → resume / verify Agent hidup
- `WTS_SESSION_REMOTE_CONTROL` / `WTS_CONSOLE_DISCONNECT` → track, no action M4

`SessionInfo` berisi: `Sid` (string), `UserName`, `SessionId` (int), `State` (enum:
`Active`, `Connected`, `ConnectQuery`, `Shadow`, `Disconnected`, `Idle`, `Listen`,
`Reset`, `Down`, `Init`).

### 17.3 Agent Launcher

`IAgentLauncher` / `AgentLauncher` meluncurkan `MonitorAgent.exe` di user session:

1. `WTSQueryUserToken(sessionId)` → primary token
2. `DuplicateTokenEx` (jika perlu) → primary token dengan `TOKEN_ASSIGN_PRIMARY`
3. `CreateEnvironmentBlock(token, false)` → environment block user
4. `SetTokenInformation(token, TokenIntegrityLevel, Medium)` → integrity Medium
5. `CreateProcessAsUser` dengan:
   - `lpApplicationName`: `AgentExePath` dari config
   - `lpCommandLine`: `MonitorAgent.exe [--agent-id <SID>]`
   - `lpCurrentDirectory`: `AgentWorkingDir` dari config
   - `lpEnvironment`: environment block dari langkah 3
   - `dwCreationFlags`: `CREATE_UNICODE_ENVIRONMENT | CREATE_NO_WINDOW | CREATE_NEW_PROCESS_GROUP`
     (tanpa `DETACHED_PROCESS` agar `GenerateConsoleCtrlEvent` berfungsi)
   - `lpStartupInfo` → `STARTUPINFOEX` dengan `PROC_THREAD_ATTRIBUTE_DESKTOP`
     = `WinSta0\Default`
6. `DestroyEnvironmentBlock` setelah launch
7. Simpan `AgentProcessInfo`: PID, SID, StartTime, RestartCount, LastHeartbeat

Semua handle dibungkus `SafeHandle` untuk cleanup deterministik. Error Win32
(access denied, privilege not held, exe not found) di-log dengan error code dan
dibungkus exception berkonteks; tidak ada catch kosong.

### 17.4 Watchdog

`IAgentWatchdog` / `AgentWatchdog` memantau proses Agen per SID:

- **Liveness check** (interval `SessionPollIntervalSeconds`, default 30s):
  - `Process.GetProcessById(pid).HasExited` atau `WaitForExit(0)`
  - WMI/EventLog query untuk deteksi crash (Application Error, .NET crash)
- **Restart policy** (exponential backoff):
  - Base delay 5s, max 5 menit, max 5 attempts/jam per SID
  - Counter direset per jam (sliding window atau bucket per jam)
  - Jika melebihi: log error kritis ke EventLog, hentikan restart, butuh intervensi manual
- **Graceful stop**: `GenerateConsoleCtrlEvent(CTRL_SHUTDOWN_EVENT, pid)`
  (membutuhkan `CREATE_NEW_PROCESS_GROUP` saat launch), wait max 10s,
  lalu `TerminateProcess` sebagai last resort.
- **CancellationToken** dari `IHostApplicationLifetime` dihormati di semua loop.

### 17.5 MonitorWorker (Main Loop)

`MonitorWorker : BackgroundService` mengimplementasikan `ExecuteAsync`:

```text
Loop (setiap SessionPollIntervalSeconds, cancellable):
  1. SessionTracker.EnumerateActiveConsoleSessions() → set SID aktif
  2. Cocokkan dengan daftar Agent hidup:
     - SID aktif tapi tidak ada Agent → launch (FR-29)
     - SID tidak aktif tapi Agent hidup → signal shutdown (FR-30)
  3. Watchdog.CheckAllAgents() → restart bila perlu (FR-32/33)
  4. Cleanup AgentProcessInfo yang sudah exit dan tidak direstart
Shutdown:
  5. Untuk setiap Agent: RequestStop, wait, force terminate
  6. SessionTracker.Dispose (unregister notification)
  7. Flush Serilog
```

### 17.6 Konfigurasi

`appsettings.json` (di folder instalasi Service) dengan binding `IOptions<ServiceOptions>`:

```json
{
  "AgentExePath": "C:\\Program Files\\MonitoringKantor\\MonitorAgent.exe",
  "AgentWorkingDir": "C:\\Program Files\\MonitoringKantor",
  "RestartPolicy": {
    "BaseDelaySeconds": 5,
    "MaxDelaySeconds": 300,
    "MaxAttemptsPerHour": 5
  },
  "SessionPollIntervalSeconds": 30
}
```

### 17.7 Logging

Serilog dengan dua sink:
- **EventLog sink**: Windows Application/System log, source `MonitoringKantorService`
- **File sink**: rotating file di `%PROGRAMDATA%\MonitoringKantor\Logs\Service\`
  (folder dibuat Service, rolling interval day, retained 31 files, shared false)

Log **tidak memuat URL, title, meeting_url, document**, atau payload data pengguna.
Hanya diagnostik lifecycle: service start/stop, session change, agent launch/restart,
watchdog action, shutdown sequence, error dengan konteks (Win32 error code, SID, path).

## 18. Struktur Proyek — Tambahan Milestone 4

```text
src/MonitorService/
├── Configuration/
│   ├── ServiceOptions.cs
│   ├── AgentLaunchOptions.cs
│   ├── RestartPolicyOptions.cs
│   └── WatchdogOptions.cs
├── Session/
│   ├── ISessionTracker.cs
│   ├── SessionTracker.cs          # P/Invoke WTSAPI32 wrapper
│   ├── SessionInfo.cs
│   └── SessionChangeEventArgs.cs
├── Agent/
│   ├── IAgentLauncher.cs
│   ├── AgentLauncher.cs           # CreateProcessAsUser
│   ├── IAgentWatchdog.cs
│   ├── AgentWatchdog.cs           # Process liveness + restart policy
│   └── AgentProcessInfo.cs
├── MonitorWorker.cs               # BackgroundService main loop
├── Program.cs                     # DI registration + Serilog
├── MonitorService.csproj
└── appsettings.json               # template
tests/MonitorService.Tests/
├── SessionTrackerTests.cs
├── AgentLauncherTests.cs
├── AgentWatchdogTests.cs
└── MonitorWorkerIntegrationTests.cs
```

## 19. Unit Test — Milestone 4

- **SessionTrackerTests**: fake `IWtsApi` untuk sequence logon/logoff/lock/unlock,
  multiple sessions, console session detection, cleanup on stop, reconnection.
- **AgentLauncherTests**: fake `IProcessManager` untuk launch dengan token/environment/
  working dir/command line benar; failure cases (token invalid, exe not found,
  access denied, CreateProcessAsUser error codes).
- **AgentWatchdogTests**: fake `IClock` + `IProcessManager` untuk process exit
  detection, restart backoff sequence, max attempts/hour limit, graceful shutdown
  wait, cancellation token honored.
- **MonitorWorkerIntegrationTests**: fake deps untuk startup enumerate, logon→launch,
  logoff→stop, lock→suspend, unlock→resume, watchdog restart, shutdown sequence.
- Semua test **tidak memerlukan desktop interaktif CI**; menjalankan di `windows-latest`
  CI tanpa login interaktif.

## 20. Continuous Integration — Milestone 4

Tambahkan trigger cabang `feature/milestone-4-service` ke `.github/workflows/ci.yml`
serta job build/test matrix Debug/Release pada `windows-latest`:

```yaml
on:
  push:
    branches:
      - feature/milestone-4-service
  pull_request:
    branches: [main]
jobs:
  build-test:
    runs-on: windows-latest
    strategy:
      matrix:
        configuration: [Debug, Release]
    steps:
      - uses: actions/checkout@v4
      - uses: actions/setup-dotnet@v4
      - run: dotnet restore
      - run: dotnet build --no-restore --configuration ${{ matrix.configuration }}
      - run: dotnet test --no-build --configuration ${{ matrix.configuration }}
```

## 21. Batas dan Risiko Milestone 4

**Di luar cakupan M4:**
- Named Pipe Agen → Service dan protokol pesan (Tugas 6)
- Monotonic clock, heartbeat terstruktur, retensi/rotasi file (Tugas 7)
- Installer, ACL folder admin-only, force-install ekstensi (Tugas 8)
- Multi-user simultan / Fast User Switching / Remote Desktop >1 session

**Risiko utama & mitigasi:**

| Risiko | Mitigasi |
|--------|----------|
| `CreateProcessAsUser` Access Denied | SYSTEM punya `SeAssignPrimaryTokenPrivilege`, `SeIncreaseQuotaPrivilege`; `SetTokenInformation` integrity Medium; log Win32 error code |
| Session 0 Isolation / UI leak | `CREATE_NO_WINDOW` flag; Agent console non-UI |
| Multi-user / Fast User Switching | M4 support satu console session; filter `WTSActive` + `WTS_CONSOLE_CONNECT`; dokumentasikan batas |
| Agent crash loop | Exponential backoff + max 5/jam; log setiap attempt; EventLog alert saat limit |
| Shutdown race | `CancellationToken` di semua loop; wait 10s → `TerminateProcess` |
| Handle/token leak | `SafeHandle` wrapper; `CloseHandle` wajib; `DestroyEnvironmentBlock` wajib |
| M4 bercampur Tugas 6/7/8 | Code review tolak pipe Agen→Service, monotonic clock, retensi, installer, ACL, force-install |

## 22. Heartbeat, Monotonic Clock, dan Retensi/Rotasi — Tugas 7

### 22.1 Prinsip Desain

Tugas 7 menambahkan lapisan keandalan komunikasi dan kebersihan data tanpa mengubah
JSON v1. Prinsipnya:

- Heartbeat hanya memindahkan sinyal liveness; tidak memindahkan payload pengguna.
- Urutan monotonic adalah sumber truth untuk ordering; `sent_at` tetap digunakan
  untuk batas hari dan serialisasi, tetapi tidak untuk deteksi duplikasi/rollback.
- Retensi dilakukan Service di folder produksi; Agen tidak berhubungan dengan file.

### 22.2 Heartbeat Terstruktur

Ditambahkan tipe pesan `heartbeat` ke protokol Tugas 6:

```json
{
  "protocol_version": 1,
  "type": "heartbeat",
  "session_id": "01HF7Y2N6M2B6Y4D2Z7R4M5N8P",
  "monotonic_sequence": 42,
  "sent_at": "2026-12-19T10:15:30+07:00"
}
```

Service menjawab `heartbeat_ack` untuk setiap heartbeat yang valid. Interval dan timeout
dikonfigurasi di Service:

```json
{
  "Heartbeat": {
    "IntervalSeconds": 15,
    "TimeoutSeconds": 45
  }
}
```

Deteksi Agen:

- **Hang:** pipe terhubung, tetapi heartbeat tidak diterima selama `TimeoutSeconds`.
- **Mati:** pipe terputus atau proses Agen tidak lagi hidup menurut `IAgentLauncher`.

`AgentWatchdog` diperluas dengan:

- `LastHeartbeatAt` per PID,
- `MissedHeartbeats`,
- pengecekan timeout tambahan pada `CheckAndRestartAsync`,
- restart menggunakan backoff yang sama, dengan log konteks `session_id` dan `pid`.

Heartbeat **dilarang** membawa `url`, `title`, `window_title`, `document`, atau
`meeting_url`. Service mereject frame berisi field tersebut untuk menjaga privasi
dan ukuran pesan.

### 22.3 Monotonic Clock

- `AgentConnectionHandler` memperbarui validator per SID sebelum memanggil
  `IAgentObservationStore.ProcessAsync`.
- Validator menyimpan `lastSequenceBySid[SID]` dan menolak pesan yang melanggar urutan.
- `sent_at` tetap ditolak jika mundur **dan** `monotonic_sequence` juga mundur,
  tetapi jika `sent_at` mundur akibat NTP/DST sementara `monotonic_sequence` naik,
  pesan tetap diterima; rollover tetap menggunakan boundary hari lokal.
- `MonitoringCoordinator` tidak perlu diubah karena tetap menerima observasi valid;
  validator bertindak sebagai gate sebelum agregasi.

### 22.4 Retensi/Rotasi File

```json
{
  "Retention": {
    "RetentionDays": 365,
    "Enabled": true
  }
}
```

- Service menjadwalkan penghapusan file lama berdasarkan umur file, dihitung dari
  tanggal `YYYY-MM-DD` pada nama file.
- Hanya file dengan ekstensi `.json` yang dipakai retensi; file temp harus diabaikan.
- Operasi retensi dijalankan sebagai singleton task periodik, dilindungi oleh
  `SemaphoreSlim` penulisan yang sudah ada, dan tidak menghapus file hari berjalan.
- Log retensi hanya mencatat: tanggal evaluasi, jumlah file dihapus, path yang dihapus,
  dan batas retensi. Tidak ada data pengguna di log retensi.

### 22.5 Struktur Proyek — Tambahan Tugas 7

```text
src/MonitorService/IPC/
├── AgentProtocolSerializer.cs        # tambah tipe heartbeat/heartbeat_ack
├── AgentConnectionHandler.cs         # tambah validator monotonic + route heartbeat
├── AgentObservationStore.cs          # tetap gateway observasi ke Core
├── IPipeServer.cs / AgentPipeServer.cs

src/MonitorService/Agent/
├── IAgentWatchdog.cs                 # tambah heartbeat state
├── AgentWatchdog.cs                  # tambah heartbeat timeout detection

src/MonitorService/Configuration/
└── ServiceOptions.cs                 # tambah Heartbeat dan Retention

tests/MonitorService.Tests/
├── IPC/AgentConnectionHandlerTests.cs    # tambah heartbeat/monotonic test
├── AgentWatchdogTests.cs                 # tambah heartbeat timeout test
└── MonitorWorkerIntegrationTests.cs      # tambah retention fake test
```

### 22.6 Unit Test — Tambahan Tugas 7

- **Heartbeat/Connection tests:** tipe `heartbeat` valid, `heartbeat_ack` valid,
  heartbeat dengan field sensitif ditolak, multi-pipe heartbeat terisolasi per SID.
- **Monotonic validator tests:** urutan naik diterima, duplikat diabaikan, turun ditolak,
  reconnect mengirim `hello` baru dengan sequence awal yang valid.
- **Watchdog tests:** heartbeat timeout memicu restart, kombinasi process exit dan
  heartbeat miss tetap aman, cancellation honored.
- **Retention tests:** direktori campuran hari berjalan/lama, file `.tmp` diabaikan,
  log retensi tidak bocor data, retention disabled melewati folder.

### 22.7 Acceptance Criteria Otomatis — Tugas 7

1. Validator urutan `monotonic_sequence` menerima/menolak/mengabaikan sesuai aturan.
2. Heartbeat tidak membawa payload sensitif dan merespons `heartbeat_ack`.
3. Watchdog mendeteksi hang via timeout heartbeat sebelum restart.
4. Retensi menghapus file lama tanpa menyentuh file hari berjalan.
5. Semua test Milestone 2/3/4/6 tetap hijau; JSON v1 tetap tidak berubah.

## 24. Installer dan Deployment — Tugas 8

### 24.1 Prinsip

Installer hanya menambah lapisan deployment dan keamanan folder; tidak mengubah
JSON v1 atau logika Service/Agen. Semua operasi sensitif dicatat ke
`%TEMP%\\MonitoringKantor-Install.log`.

### 24.2 Bundle dan Lokasi Instalasi

Paket instalasi menggunakan **WiX Toolset v4** untuk MSI/bundle. Lokasi default:

```text
C:\\Program Files\\MonitoringKantor\\
```

Urutan instalasi:

1. Validasi prerequisites Windows dan .NET runtime jika diperlukan.
2. Buat folder instalasi.
3. Salin `MonitorService.exe`, `MonitorAgent.exe`,
   `MonitorAgent.NativeHost.exe`, ekstensi browser, dan template konfigurasi.
4. Daftarkan Service menggunakan custom action yang memanggil `sc create`.
5. Terapkan ACL folder admin-only untuk data dan log.
6. Daftarkan native host dan tulis policy force-install ekstensi.
7. Jalankan Service.

### 24.3 Service Registration via `sc create`

Custom action installer menjalankan:

```text
sc create MonitoringKantorService binPath= "C:\\Program Files\\MonitoringKantor\\MonitorService.exe" start= auto obj= LocalSystem errorcontrol= severe
sc failure MonitoringKantorService reset= 86400 actions= restart/60000
sc start MonitoringKantorService
```

Catatan:
- Service name adalah `MonitoringKantorService`.
- Recovery: reset counter setiap 86400 detik (1 hari), aksi restart setelah
  60000 ms (1 menit).
- Uninstaller menjalankan `sc stop`, `sc delete`, lalu menghapus Service.

### 24.4 ACL Folder Admin-Only

Folder yang diatur ACL:

```text
C:\\ProgramData\\MonitoringKantor\\Data\\
%PROGRAMDATA%\\MonitoringKantor\\Logs\\Service\\
```

Installer mematikan inheritance dan hanya memberikan akses penuh kepada:

- `SYSTEM`
- `BUILTIN\\Administrators`

Tidak ada entri untuk `Everyone`, `Users`, atau identitas lain. Service berjalan
sebagai `SYSTEM` sehingga tetap bisa menulis. User biasa ditolak menulis ke
folder data/logs.

### 24.5 Force-Install Ekstensi Browser

#### Chrome/Edge

Installer menulis policy registry:

```text
HKLM\\Software\\Policies\\Google\\Chrome\\ExtensionInstallForcelist
HKLM\\Software\\Policies\\Microsoft\\Edge\\ExtensionInstallForcelist

Value name : 1
Value data : "<extension_id>;<update_url>"
```

- `extension_id` adalah ID ekstensi resmi dari manifest produksi.
- `update_url` adalah URL update resmi ekstensi; browser menggunakannya untuk
  memperbarui ekstensi secara otomatis. Installer hanya menetapkan policy awal;
  perubahan `update_url` di masa depan disebarkan melalui policy yang sama.

#### Firefox

Installer menulis file:

```text
C:\\Program Files\\Mozilla Firefox\\distribution\\policies.json
```

Isi menggunakan `ExtensionSettings` untuk memaksa instalasi ID ekstensi resmi.

Catatan penting:
- Folder `distribution` ada di **sibling folder dari executable Firefox**,
  bukan folder bernama "Mozilla Policies".
- Installer membuat folder `distribution` jika belum ada.

### 24.6 Uninstaller

Uninstaller:

- Menghapus policy/registry force-install Chrome/Edge.
- Menghapus `policies.json` Firefox.
- Menghapus native host registration.
- `sc stop` dan `sc delete` untuk Service.
- Menghapus file instalasi dari `C:\\Program Files\\MonitoringKantor\\`.

Uninstaller **mempertahankan**:

```text
%PROGRAMDATA%\\MonitoringKantor\\Data\\
%PROGRAMDATA%\\MonitoringKantor\\Logs\\
```

Jika ada file JSON hari berjalan atau folder tidak kosong, uninstaller
memberikan peringatan dan tidak menghapus data untuk audit.

### 24.7 Struktur Proyek — Tambahan Tugas 8

```text
src/Installer/
├── Bundle.wxs
├── Package.wxs
├── ServiceRegistration.wxs
├── FolderAcl.wxs
├── BrowserPolicy.wxs
└── CustomActions/
    ├── ServiceCustomActions.cs
    ├── AclCustomActions.cs
    └── BrowserPolicyCustomActions.cs

tests/Installer.Tests/
├── DeploymentMetadataTests.cs
└── AclPolicyTests.cs
```

### 24.8 Unit Test — Tambahan Tugas 8

- Metadata deployment: lokasi instalasi, service name, dan urutan custom action
  sesuai desain.
- ACL policy: verifikasi inheritance dimatikan dan ACE hanya untuk `SYSTEM` dan
  `Administrators` pada folder data/logs.
- Browser policy: verifikasi format registry Chrome/Edge dan konten
  `policies.json` Firefox sesuai manifest resmi.

### 24.9 Batas Tugas 8

JSON v1 tidak berubah. Logika Service/Agen tidak diubah. Distribusi enterprise
melalui AD/group policy server, domain join, atau installer multi-PC berada di
luar cakupan. Tugas 9 dinyatakan keluar dari desain ini.

## 25. Batas dan Risiko Tambahan Tugas 7

**Di luar cakupan Tugas 7:**
- Installer, ACL admin-only, force-install ekstensi, dan registrasi produksi (Tugas 8).
- Tugas 9, pengujian manusia akhir, dan publikasi rollout berada di luar cakupan.

**Risiko tambahan:**

| Risiko | Mitigasi |
|--------|----------|
| Heartbeat membawa data sensitif | Validasi strict di Service; reject field tidak diizinkan |
| Retensi menghapus file aktif | Evaluasi berdasarkan nama tanggal; file hari berjalan dikecualikan |
| Urutan sequence crash setelah restart | Agen mengirim `hello` baru setelah koneksi baru; sequence direset per SID |
| Jam sistem melompat | Urutan monotonic tetap naik; log perbedaan `sent_at` untuk forensik |

