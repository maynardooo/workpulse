# SRS — Aplikasi WorkPulse (State-Transition Lifecycle Logging)

**Status:** v2 selesai dan diverifikasi (build 0 error, 11/11 test lolos).
Kode berada di `src/WorkPulse.Core/`, `src/WorkPulse.Service/`, `src/WorkPulse.Agent/`,
dan `tests/WorkPulse.Core.Tests/`, `tests/WorkPulse.Service.Tests/`.

Kontrak output: `docs/JSON-SCHEMA.md` (JSONL v2 final).
Browser extension, native messaging, dan semua fitur Milestone 3 v1 (browser URL, Meet,
dl.) **diluar cakupan v2**. Proyek v1 (`MonitoringKantor.*`) masih ada di solution
sampai v2 terbukti jalan di Windows.

## 1. Tujuan dan Ruang Lingkup

Aplikasi Windows mencatat penggunaan satu PC dan menghasilkan satu file JSONL per
hari per PC. Komponen akhirnya adalah Windows Service (Session 0), Agen pada sesi
pegawai. Server, dashboard, sinkronisasi beberapa PC, driver kernel, serta
perekaman isi ketikan atau percakapan berada di luar cakupan.

Setiap waktu dari boot sampai shutdown diklasifikasikan ke 6 state siklus hidup.
Catatan hanya ditulis saat terjadi transisi state — bukan polling per detik.
Ini mencegah kehilangan data saat mati listrik mendadak dan mengurangi volume
data secara signifikan (~50 baris/hari, bukan 28.800).

## 2. Model Data dan Format File

Detail lengkap ada di `docs/JSON-SCHEMA.md`. Ringkasan:

- Satu file JSONL per hari: `activity_YYYY-MM-DD.jsonl`.
- Setiap baris: satu objek JSON, tidak ada `[...]` dan tidak ada koma di akhir baris.
- `start`, `end`: ISO 8601 dengan offset zona waktu.
- `dur`: durasi detik (integer); `SHUTDOWN` = 0.
- `state`: salah satu dari 6 state (tabel di bagian 3).
- `app`: nama proses (`SYSTEM` untuk `sleep_hibernate` dan `shutdown`).
- `title`: judul jendela / keterangan.
- Lokasi: `C:\ProgramData\WorkPulse\Data\`.
- Setiap baris ditulis (append) segera saat transisi terjadi, di-flush dengan
  `FileOptions.WriteThrough` untuk ketahanan mati listrik. Tidak ada rollover
  tengah malam — file harian ditulis seiring transisi terjadi.

## 3. Enam State Siklus Hidup

| State | Kondisi | app | title |
|---|---|---|---|
| `boot_login_screen` | Service jalan setelah boot, belum ada user login | `SYSTEM` | `Windows Sign-in` |
| `desktop_idle` | Sudah login, tapi tidak ada input ≥ 3 menit | Nama proses foreground | Judul foreground (atau kosong) |
| `active_app` | Berinteraksi dengan aplikasi foreground | Nama proses foreground | Judul foreground (termasuk dokumen Office) |
| `locked` | Layar terkunci (Win+L / otomatis) | `SYSTEM` | `Lock Screen` |
| `sleep_hibernate` | Mode tidur/hibernate | `SYSTEM` | `System Sleep` |
| `shutdown` | Sistem dimatikan/restart | `SYSTEM` | `System Shutdown` |

Timeline kontinu: `end` satu state = `start` state berikutnya, tanpa celah.

## 4. Functional Requirements

### 4.1 State Machine dan Service (Session 0)

- **FR-01** Service berjalan sebagai `LocalSystem` di Session 0 dan menggunakan
  `Microsoft.Extensions.Hosting.WindowsServices` (Worker Service).
- **FR-02** Service memulai blok `boot_login_screen` saat start setelah boot.
- **FR-03** Saat `WTS_SESSION_LOGON` (console session): Service menutup blok
  `boot_login_screen`, menerima laporan dari Agent, dan meluncurkan Agent di
  sesi pengguna via `CreateProcessAsUser` / `WTSQueryUserToken`.
- **FR-04** Saat `WTS_SESSION_LOCK`: Service menutup blok terakhir, mulai blok
  `locked` dengan `app=SYSTEM`, `title=Lock Screen`.
- **FR-05** Saat `WTS_SESSION_UNLOCK`: Service menutup blok `locked`, kembali ke
  state sebelum kunci.
- **FR-06** Saat `PBT_APMSUSPEND`: Service mulai blok `sleep_hibernate`; durasi
  tidur tidak dihitung sebagai waktu aktif.
- **FR-07** Saat `PBT_APMRESUMEAUTOMATIC`: Service menutup blok tidur, kembali ke
  state sebelum tidur.
- **FR-08** Saat `SERVICE_CONTROL_PRESHUTDOWN` / `SERVICE_CONTROL_SHUTDOWN`:
  Service tutup blok terakhir, tulis baris `shutdown` dengan `dur=0`, lalu
  tutup file dengan aman.
- **FR-09** Service menerima `state_transition` dari Agent via Named Pipe dan

### 4.2 Agent (User Session)

- **FR-11** Agent hanya mengirim `state_transition` ke Service saat state
  berubah (tidak ada polling per detik).
- **FR-12** Debounce 2 detik untuk perubahan window/app foreground (abaikan
  Alt+Tab sesaat).
- **FR-13** Deteksi idle via `GetLastInputInfo`: tidak ada input keyboard/mouse
  selama 3 menit → state `desktop_idle`; ada input lagi → kembali ke
  `active_app` dengan nama app foreground saat itu.
- **FR-14** Jika sinyal meeting aktif, state selalu `active_app`.
- **FR-15** Nama dokumen Office dicatat di `title` bila tersedia
  (contoh: `Laporan.docx - Word`).
- **FR-16** Pipe: `WorkPulse.Agent.{SID}`, length-prefixed framing 4 byte
  little-endian, snake_case, monotonic sequence per pengiriman.
- **FR-17** Reconnect otomatis dengan backoff eksponensial (1s → 2s → … → 30s
  maksimal) saat pipe putus; Agent tidak crash.
- **FR-18** Logging Agent ke `C:\ProgramData\WorkPulse\Logs\Agent\agent-YYYYMMDD.log`
  (satu baris per transisi + error; tidak ada log per detik).

### 4.3 IPC dan Keamanan Pipe

- **FR-19** Pipe ACL: `LocalSystem` + `Administrators` FullControl; user SID
  `ReadWrite | Synchronize`. Tidak ada `Everyone`.
- **FR-20** Validasi SID: tidak membuat pipe / meluncurkan Agent kalau SID user
  `UNKNOWN`; tunda sampai SID valid.
- **FR-21** Service memvalidasi semua pesan dan menolak input yang tidak dikenali.


## 5. Di Luar Cakupan v2

- Ekstensi browser dan native messaging (Milestone 3 v1, diluar cakupan v2).
- Server, dashboard, sinkronisasi multi-PC.
- Retensi/rotasi file lama (Tugas 7 v1).
- Installer WiX, ACL folder admin-only, force-install ekstensi (Tugas 8 v1).
- Multi-user bersamaan / Fast User Switching / Remote Desktop >1 session.
- Uji manual akhir (Tugas 9).

## 6. Definisi Selesai v2

1. Build 0 error, semua test lolos (11 test: 7 Core + 4 Service).
2. `dotnet build` dan `dotnet test` lulus pada Debug dan Release.
3. Dokumentasi v2 (SRS, ARCHITECTURE, JSON-SCHEMA) mencerminkan kode final.
4. Proyek v1 (`MonitoringKantor.*`) tetap ada di solution sampai v2 terbukti
   jalan di Windows.
5. Tidak ada push ke GitHub tanpa persetujuan Toshi.
### 4.4 Non-Functional Requirements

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
  menutup blok lama lalu membuka blok baru.
- **FR-10** Service adalah satu-satunya penulis file JSONL. Agent tidak menulis
  file data langsung.