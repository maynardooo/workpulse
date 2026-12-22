# ARCHITECTURE — Aplikasi WorkPulse

**Status:** v2 selesai dan diverifikasi (build 0 error, 11/11 test lolos).

Referensi: `docs/SRS.md`, `docs/JSON-SCHEMA.md` (JSONL v2).

## 1. Prinsip dan Batas Komponen

Solusi v2 tetap tiga komponen: Windows Service sebagai penjaga/penulis,

```mermaid
graph TD
    A[WorkPulseAgent<br/>User Session / Sesi Pegawai] -->|Named Pipe<br/>WorkPulse.Agent.{SID}<br/>state_transition + hello| S[WorkPulseService<br/>Session 0 / SYSTEM / Penulis JSONL]
    S --> C[WorkPulse.Core<br/>Domain + Storage + Collection]
    C --> W[JsonLStateWriter<br/>Append-only JSONL + WriteThrough]
    W --> D[C:\ProgramData\WorkPulse\Data\activity_YYYY-MM-DD.jsonl]
    A -. Log file .-> G[C:\ProgramData\WorkPulse\Logs\Agent\agent-YYYYMMDD.log]
    S -. Service log .-> L[C:\ProgramData\WorkPulse\Service\Logs\workpulse-service-.log]
```

Trust boundary berada antara proses pengguna (Agent) dan Service SYSTEM.
Pesan dari Agent tidak boleh memilih path output produksi. Core tidak
mengetahui Named Pipe, native messaging, WebRTC, Win32, registry, atau
identity pengguna. Pipe memiliki trust boundary dan desain tersendiri.
Agen pada sesi pegawai sebagai collector. Core library memisahkan business
logic dari API Windows. Tidak ada ekstensi browser, native host, atau native
messaging di v2 (diluar cakupan).

## 2. Struktur Proyek

```text
src/WorkPulse.Core/
├── Domain/
│   ├── ComputerState.cs          # Enum: 6 state siklus hidup
│   ├── StateTransition.cs        # Record: satu baris JSONL
│   └── StateTransitionEvent.cs   # Record: pesan pipe Agent → Service
├── Collection/
│   └── IClock.cs                 # Jam yang dapat diganti untuk test
└── Storage/
    ├── IJsonLStateWriter.cs      # Interface: penulis JSONL
    └── JsonLStateWriter.cs       # Implementasi: append + WriteThrough
src/WorkPulse.Service/
├── Configuration/
│   ├── ServiceOptions.cs
│   ├── AgentLaunchOptions.cs
│   ├── RestartPolicyOptions.cs
│   ├── WatchdogOptions.cs
│   └── HeartbeatOptions.cs
├── Session/
│   ├── ISessionTracker.cs
│   ├── SessionTracker.cs         # P/Invoke WTSAPI32 wrapper
│   ├── SessionInfo.cs
│   └── SessionChangeEventArgs.cs
├── Agent/
│   ├── IAgentLauncher.cs
│   ├── AgentLauncher.cs          # Stub: CreateProcessAsUser (implMenunggu)
│   ├── IAgentWatchdog.cs
│   └── AgentWatchdog.cs          # Stub: process liveness + restart
├── IPC/
│   ├── IPipeServer.cs
│   ├── PipeServerManager.cs      # Kelola AgentPipeServer per-SID
│   ├── AgentPipeServer.cs        # Named Pipe server dengan ACL
│   ├── AgentConnectionHandler.cs # Handler pesan state_transition / heartbeat
│   ├── MonotonicSequenceValidator.cs
│   ├── LengthPrefixedFraming.cs
│   └── IStateTransitionHandler.cs
├── StateMachine.cs               # Pemilik state machine + penulis JSONL

## 3. Domain Model

Gunakan immutable records dan enum untuk `ComputerState`, `StateTransition`,
dan `StateTransitionEvent`. Model menyimpan nilai yang sesuai dengan JSONL v2;
serializer memetakan enum dan nama field ke snake_case.

`StateTransition` berisi `start`, `end`, `dur` (detik integer), `state`,
`app`, dan `title`. `StateTransitionEvent` adalah pesan pipe yang dikirim
Agent ke Service saat state berubah.

`IClock` dan `SystemClock` menyediakan jam yang dapat diganti untuk test,
hindari pemakaian `DateTime.Now` tersebar.

## 4. State Machine (Service)

`StateMachine` adalah pemilik state timeline dan satu-satunya penulis JSONL.
Transisi yang dikelola:

- `boot_login_screen` → `active_app` (saat user logon, via `OnUserLogon`)
- `active_app` ↔ `desktop_idle` (berdasarkan idle dari Agent, via `ApplyAgentEvent`)
- Any → `locked` (saat `WTS_SESSION_LOCK`, via `OnScreenLocked`)
- `locked` → previous state (saat `WTS_SESSION_UNLOCK`, via `OnScreenUnlocked`)
- Any → `sleep_hibernate` (saat `PBT_APMSUSPEND`, via `OnSystemSleep`)
- `sleep_hibernate` → previous state (saat `PBT_APMRESUMEAUTOMATIC`, via `OnSystemWake`)
- Any → `shutdown` (saat `SERVICE_CONTROL_PRESHUTDOWN`/`SHUTDOWN`, via `OnSystemShutdownAsync`)

Setiap transisi menutup blok state lama dan membuka blok baru, lalu menulis
baris JSONL segera via `JsonLStateWriter`. Timeline kontinu tanpa celah.

`StateMachine` mengimplementasikan `IStateTransitionHandler` dan dipanggil
oleh `AgentConnectionHandler` saat Agent mengirim pesan `state_transition`
via Named Pipe.
├── MonitorWorker.cs              # BackgroundService: loop utama + event sesi

## 5. Collection dan Agent (User Session)

`WindowsMonitoringCollector` mengisolasi Win32 API:

- `GetForegroundWindow` serta query proses/judul jendela;
- `GetLastInputInfo` untuk idle (durasi sejak input terakhir);

Agent (`Program.cs`) menjalankan loop pengumpulan dan pengiriman:

1. Koneksi ke Named Pipe `WorkPulse.Agent.{SessionId}` dengan handshake
   `hello` / `welcome`.
2. Setiap 1 detik: capture observasi dari collector, tentukan state saat ini.
3. Jika state aktif (ActiveApp) dan window foreground berganti: debounce 2 detik
   sebelum melaporkan (abaikan Alt+Tab sesaat).
4. Jika state berubah (ActiveApp ↔ DesktopIdle, atau window berganti setelah
   debounce): kirim `state_transition` via pipe dengan monotonic sequence.
5. Jika state tidak berubah: tidak mengirim apa pun (tidak ada polling per detik).

`ResolveState` menentukan state dari observasi:
- Jika ada sinyal meeting → `active_app`
- Jika idle ≥ 3 menit → `desktop_idle`
- Sebaliknya → `active_app`

## 6. IPC dan Named Pipe

Pipe: `WorkPulse.Agent.{SID}`, dibuat Service di Session 0, diakses Agent di
sesi pengguna.

Framing: length-prefix 4 byte little-endian, lalu payload UTF-8 JSON.

## 7. MonitorWorker (Main Loop)

`MonitorWorker : BackgroundService` mengimplementasikan `ExecuteAsync`:

```text
Startup:
  1. Mulai pipe server per-SID
  2. Mulai SessionTracker (WTSAPI32 notifikasi)
  3. Subscribe SystemEvents (PowerModeChanged, SessionEnding) — critical untuk sleep/hibernate/shutdown
  4. StateMachine.StartBootLoginScreen()
  5. Launch Agent untuk sesi console yang sudah login

Loop (setiap SessionPollIntervalSeconds, cancellable):
  5. Enumerate sesi console aktif → cocokkan dengan daftar Agent hidup
  6. Sesi aktif tanpa Agent → launch (jika SID valid)
  7. Agent hidup tanpa sesi aktif → stop + unregister
  8. Watchdog.CheckAndRestart() → restart Agent crash/hang

Shutdown:
  9. Untuk setiap Agent: RequestStop, wait, force terminate
  10. Unsubscribe SystemEvents
  11. SessionTracker.Dispose (unregister notifikasi)
  12. Flush Serilog
```

Event sesi (`WM_WTSSESSION_CHANGE` via hidden window pada dedicated STA thread):

- `WTS_SESSION_LOGON` → `StateMachine.OnUserLogon()`, launch Agent
- `WTS_SESSION_LOGOFF` → stop Agent untuk SID tersebut
- `WTS_SESSION_LOCK` → `StateMachine.OnScreenLocked()`
- `WTS_SESSION_UNLOCK` → `StateMachine.OnScreenUnlocked()`
- `WTS_CONSOLE_CONNECT` / `WTS_CONSOLE_DISCONNECT` → track, no action
- `WTS_SESSION_REMOTE_CONTROL` / `Unknown` → no action

Hanya console session (Session 1+) yang diproses; Session 0 diabaikan.

### Power & Session Events via SystemEvents (.NET 8)

`MonitorWorker` subscribe `Microsoft.Win32.SystemEvents` untuk event yang tidak dikirim via WTS:

| Event .NET | Win32 Source | Handler | Action |
|------------|--------------|---------|--------|
| `PowerModeChanged` (Suspend) | `PBT_APMSUSPEND` | `OnPowerModeChanged` | `StateMachine.OnSystemSleep(Now)` |
| `PowerModeChanged` (Resume) | `PBT_APMRESUMEAUTOMATIC` | `OnPowerModeChanged` | `StateMachine.OnSystemWake(Now)` |
| `SessionEnding` (SystemShutdown) | `WM_QUERYENDSESSION` / `WM_ENDSESSION` | `OnSessionEnding` | `StateMachine.OnSystemShutdownAsync(Now)` |

**Catatan kritis:** `SystemEvents` di .NET 8 (sejak PR #53467, .NET 6) membuat hidden window + message loop thread sendiri saat subscription pertama. **Mungkin** jalan di Windows Service Session 0, TAPI:
- Dokumentasi Microsoft: "In a Windows service, unless a hidden form is used or the message pump has been started manually, this event will not be raised."
- Perilaku **harus diuji di Windows** (lihat `docs/TEST-WINDOWS-TEMUAN-1.md`).

**Fallback Service-Native (jika SystemEvents gagal):**
Override `ServiceBase` virtual methods di custom `ServiceBase` subclass:
```csharp
protected override bool OnPowerEvent(PowerBroadcastStatus powerStatus) {
    if (powerStatus == PowerBroadcastStatus.Suspend) OnSystemSleep(Now);
    if (powerStatus == PowerBroadcastStatus.Resume) OnSystemWake(Now);
    return true;
}
protected override void OnShutdown() => OnSystemShutdownAsync(Now);
protected override void OnSessionChange(SessionChangeDescription changeDescription) {
    // Handle Lock/Unlock/Logon/Logoff jika WTS tidak sampai
}
```
Set `CanHandlePowerEvent = true`, `CanShutdown = true`, `CanHandleSessionChangeEvent = true` di `ServiceBase`.

Keputusan implementasi fallback ditunda sampai hasil uji Windows (lihat `docs/TEST-WINDOWS-TEMUAN-1.md`).

## 8. Konfigurasi dan Logging

`appsettings.json` (di folder instalasi Service) dengan binding
`IOptions<ServiceOptions>`:

```json
{
  "AgentExePath": "C:\\Program Files\\WorkPulse\\WorkPulseAgent.exe",
  "AgentWorkingDir": "C:\\Program Files\\WorkPulse",
  "RestartPolicy": {
    "BaseDelaySeconds": 5,
    "MaxDelaySeconds": 300,
    "MaxAttemptsPerHour": 5
  },
  "SessionPollIntervalSeconds": 30
}
```

Logging Serilog dengan sink Console dan File rotating. Service log hanya
diagnostik lifecycle: service start/stop, session change, agent launch/restart,
watchdog action, shutdown sequence, error dengan konteks (Win32 error code,
SID, path). Log **tidak memuat URL, title, atau payload data pengguna**.

Agent logging ke `C:\ProgramData\WorkPulse\Logs\Agent\agent-YYYYMMDD.log`
(satu baris per transisi + error; tidak ada log per detik).

## 9. Non-Functional Requirements

- **NFR-01** Target .NET 8, nullable dan implicit usings aktif, hanya Windows.
- **NFR-02** Business logic murni dipisah dari Windows API melalui interface
  (`IJsonLStateWriter`, `IClock`, `ISessionTracker`, `IAgentLauncher`,
  `IAgentWatchdog`).
- **NFR-03** Tidak ada catch kosong. Setiap catch log dengan konteks atau
  bungkus ulang exception.
- **NFR-04** Akses state bersama aman dari race condition (`lock` /
  `SemaphoreSlim`) dan mendukung graceful shutdown via `CancellationToken`.
- **NFR-05** Setiap modul (domain, storage, IPC) wajib punya unit test xUnit.
- **NFR-06** Tidak ada screenshot; scope pencatatan lokal 1 PC, Windows only.
- **NFR-07** Service harus testable tanpa desktop interaktif: semua dependency
  Windows (WTSAPI, CreateProcessAsUser, dll) dibungkus di interface dengan
  implementasi fake untuk unit test.
- **NFR-08** Semua handle Windows dibungkus di `SafeHandle` atau `IDisposable`
  untuk cleanup deterministik; tidak ada kebocoran handle/token.
- **NFR-09** Build/test Debug dan Release lulus pada CI Windows.
- **NFR-10** Multi-user / Fast User Switching: v2 hanya mendukung satu user
  console aktif. Dokumentasikan keterbatasan.

## 10. Batas dan Risiko

**Di luar cakupan v2:**
- Ekstensi browser dan native messaging (Milestone 3 v1)
- Retensi/rotasi file lama (Tugas 7 v1)
- Installer WiX, ACL folder admin-only, force-install ekstensi (Tugas 8 v1)
- Server, dashboard, sinkronisasi multi-PC
- Multi-user bersamaan / Fast User Switching / Remote Desktop >1 session

**Risiko utama & mitigasi:**

| Risiko | Mitigasi |
|--------|----------|
| `CreateProcessAsUser` Access Denied | SYSTEM punya privilege yang diperlukan; `SetTokenInformation` integrity Medium; log Win32 error code |
| Session 0 Isolation / UI leak | `CREATE_NO_WINDOW` flag; Agent console non-UI |
| Agent crash loop | Exponential backoff + max 5/jam; log setiap attempt |
| Shutdown race | `CancellationToken` di semua loop; graceful wait → force terminate |
| Handle/token leak | `SafeHandle` wrapper; `CloseHandle` wajib |
| Mati listrik mendadak | Setiap baris JSONL di-flush dengan `WriteThrough` segera ditulis |
Batas maksimum 1 MiB per pesan.

Protokol pesan (snake_case):
- `hello` → `welcome` (handshake awal, reset monotonic sequence)
- `state_transition` → `ack` (Agent kirim transisi state, Service tulis JSONL)
- `heartbeat` → `heartbeat_ack` (deteksi hang Agent)

Monotonic sequence: diawali dari 1, naik setiap pengiriman per SID.
Service menolak duplikat atau urutan yang melanggar.

Pipe ACL (P/Invoke `CreateNamedPipe` dengan `SECURITY_ATTRIBUTES`):
- `LocalSystem` + `Administrators`: FullControl
- User SID: `ReadWrite | Synchronize`
- Tidak ada `Everyone`; tidak ada pipe dengan SID `UNKNOWN` (validasi SID,
  tunda sampai user login).
├── Program.cs                    # DI registration + Serilog
└── WorkPulse.Service.csproj
src/WorkPulse.Agent/
├── Program.cs                    # Loop state-transition, debounce 2 detik
├── AgentObservation.cs           # Record: observasi dari collector
├── WindowsMonitoringCollector.cs # Win32: foreground window + GetLastInputInfo
├── Ipc/
│   ├── StateTransitionSender.cs  # IPC client: hello + state_transition
│   └── LengthPrefixedFraming.cs  # Framing: 4-byte length-prefixed
└── WorkPulse.Agent.csproj
tests/WorkPulse.Core.Tests/
├── StateTransitionTests.cs
├── JsonLStateWriterTests.cs
├── TestReport.cs
└── WorkPulse.Core.Tests.csproj
tests/WorkPulse.Service.Tests/
├── StateMachineTests.cs
├── MockJsonLStateWriter.cs
└── WorkPulse.Service.Tests.csproj
```

`WorkPulse.Service` dan `WorkPulse.Agent` mereferensikan `WorkPulse.Core`.
Proyek test baru juga mereferensikan Core. Proyek v1 (`MonitoringKantor.*`)
masih ada di solution sampai v2 terbukti jalan di Windows.