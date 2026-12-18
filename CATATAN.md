# Catatan scaffolding C#/.NET (Milestone 1)

Pengganti scaffolding Go di `~/workspace/proactivity/monitoring-kantor-scaffold/`
(yang **tidak diubah/dihapus** — hanya dijadikan referensi template GitHub,
LICENSE, dan struktur `.clinerules`). Alasan penggantian: rencana lengkap
terbaru menetapkan bahasa **C#/.NET** (bukan Go), 3 komponen (Service + Agen +
Ekstensi browser), dan output JSON harian.

## Yang sudah jadi
- Solution `monitoring-kantor.sln` (.NET 8): `src/MonitorService`
  (Worker Service, `AddWindowsService`, stub `MonitorWorker`) dan
  `src/MonitorAgent` (console stub, TODO port activity_logger.py).
  Namespace root `MonitoringKantor`.
- `src/Extension/`: `chrome/manifest.json` (Manifest V3, permissions
  `tabs` + `nativeMessaging` + `storage`, service worker `background.js`),
  `firefox/manifest.json` (WebExtension MV3 setara, `background.scripts`),
  `firefox/background.js`, dan `native-messaging-host.json` (template host,
  path + extension ID masih TODO).
- `docs/JSON-SCHEMA-DRAFT.md` + `docs/example-2026-12-18.json` — **DRAFT
  Tugas 1**: skema JSON v1 (ringkasan harian + `state_periods` + `activity_periods`
  + `session_events`) dan contoh satu hari kerja (data fiktif, semua total
  sudah konsisten dengan periodenya: state 86400 detik, active 28980 detik).
  Berlabel DRAFT — menunggu persetujuan sebagai v1.
- `.clinerules` — standar proyek diadaptasi ke C#/.NET (documentation-first,
  High untuk rencana / Medium untuk coding, error handling eksplisit tanpa
  catch kosong, xUnit per modul, Conventional Commits, 5 milestone).
- CI GitHub Actions (`dotnet restore` / `dotnet build` / `dotnet test`,
  `windows-latest`), `.gitignore` standar .NET/Visual Studio, README,
  CONTRIBUTING, LICENSE (MIT), template issue/PR.

## Yang masih placeholder (sengaja, bukan kelupaan)
- `docs/SRS.md` dan `docs/ARCHITECTURE.md` — ditulis Cline di Plan Mode
  (penalaran High) dan disetujui dulu sebelum coding. Jangan diisi sekarang
  supaya tidak mendahului keputusan desain.
- `Program.cs` Service & Agen — stub saja; logika penuh di Milestone 2–4.
- `background.js` (Chrome & Firefox) — stub; deteksi streaming Meet yang
  sebenarnya butuh content script (TODO di file).
- `native-messaging-host.json` — `path` dan `allowed_origins` masih
  `TODO_...`; diisi installer (Tugas 8) dengan path instalasi + extension ID
  sebenarnya. File ini juga memakai `allowed_extensions` untuk Firefox.
- Test xUnit (`tests/`) — baru smoke test placeholder; test nyata di
  Milestone 2 (domain/storage) dan Milestone 3 (IPC).

## Tambahan di luar brief (dengan alasan)
- Proyek test xUnit (`tests/MonitorService.Tests`, `tests/MonitorAgent.Tests`)
  ditambahkan supaya `dotnet test` di CI bermakna (tanpa test project, CI
  tidak menguji apa-apa).
- `src/Extension/firefox/background.js` ditambahkan — brief hanya menyebut
  `background.js` Chrome, tapi manifest Firefox butuh file background sendiri.
- `scripts/build.ps1` / `install.ps1` TIDAK dibuat — itu Milestone 5
  (dan installer Tugas 8); belum waktunya di Milestone 1.
- Belum ada proyek library bersama (domain/IPC/storage) — itu Milestone 2–3.

## Yang perlu kamu putuskan
1. **Struktur JSON v1** — setujui / revisi `docs/JSON-SCHEMA-DRAFT.md`
   + `docs/example-2026-12-18.json` (lihat 4 pertanyaan terbuka di akhir
   dokumen skema: username di JSON, periode `boot`, nama file harian,
   lokasi folder data).
2. **Nama repo** — default `monitoring-kantor` (akun `maynardooo`).
3. **Lisensi** — default MIT di file LICENSE; ganti kalau mau yang lain.
4. **Auto-setup ekstensi via policy** — sudah diputuskan (force-install,
   tanpa minta izin user; dikerjakan installer Tugas 8). Yang masih
   terbuka: ekstensi di-host di mana (Chrome Web Store / Edge Add-ons /
   self-hosted update URL) — perlu diputuskan sebelum Tugas 3.
5. **Sisi server** — di luar cakupan tahap ini (pencatatan lokal 1 PC saja).
   Dashboard/sync/gov-mirror jadi dokumen/repo terpisah bila nanti dibutuhkan.
6. **Dasar hukum / pemberitahuan ke pegawai** — sengaja belum dibahas di
   rencana; keputusan terbuka sebelum dipakai di PC pegawai sungguhan.

## Catatan verifikasi
- Tidak ada file Go (`.go`) di folder ini.
- `dotnet` tidak tersedia di mesin ini, jadi solution **belum dicoba
  compile** — build pertama dilakukan di laptop/PC Windows
  (`dotnet build` + `dotnet test`).
- JSON contoh dan ketiga manifest ekstensi sudah divalidasi sintaksnya
  (parse JSON berhasil).
