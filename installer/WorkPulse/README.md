# WorkPulse Installer — MSI (WiX 5)

Installer MSI untuk client WorkPulse (Service + Agent).

## Aturan keras

- **Proyek ini TIDAK PERNAH masuk `workpulse.sln`** dan **TIDAK PERNAH
  di-build di Linux.** WiX hanya didukung di Windows; menambahkan
  proyek ini ke `.sln` akan merusak CI Linux.
- **UpgradeCode JANGAN PERNAH DIUBAH** (lihat di bawah).
- **Tidak ada custom action** di MSI — `ServiceInstall`/`ServiceControl`
  bawaan WiX sudah cukup.
- **Tidak ada code signing di v1.0.0.** Periksa SHA-256 MSI dengan
  file `.sha256` dari Release sebelum instalasi.

## UpgradeCode — JANGAN PERNAH DIUBAH

```
325BCCD2-92C8-492B-9A4D-168FE9DDC837
```

Nilai ini adalah identitas permanen produk di `Package.wxs`. Mengubahnya
membuat Windows Installer menganggap MSI berikutnya sebagai produk yang
berbeda: upgrade MSI-ke-MSI berhenti bekerja dan instalasi lama tidak
terhapus otomatis.

## Skema versi

Satu nomor versi untuk satu rilis client: **`X.Y.Z` dari tag rilis
`vX.Y.Z`** (mis. tag `v1.0.0` → versi `1.0.0`). Dipakai di tiga tempat
sekaligus:

| Tempat | Cara |
|---|---|
| `ProductVersion` MSI | `-p:WorkPulseVersion=X.Y.Z` saat `dotnet build` (lihat di bawah); Windows Installer memakai `X.Y.Z.0` |
| `AssemblyVersion`/`FileVersion` kedua exe | stempel saat publish: `/p:Version=X.Y.Z /p:AssemblyVersion=X.Y.Z /p:FileVersion=X.Y.Z` |
| `agent_version` di dashboard | mengalir otomatis dari versi assembly Service |

Tanpa stempel, `agent_version` tetap `1.0.0.0` dan mekanisme update
Agent buta. Sumber kebenaran versi rilis tetap **tag git**.

## Cara build

### CI (jalur utama)

Job `build-msi` di `.github/workflows/ci.yml` (`windows-latest`):

1. Publish Service + Agent self-contained `win-x64` dengan stempel versi
   ke `installer/WorkPulse/publish/service` dan
   `.../publish/agent`.
2. `dotnet build` proyek ini dengan properti:
   `-p:WorkPulseVersion=X.Y.Z -p:PublishServiceDir=... -p:PublishAgentDir=...`
   — daftar file publish (grup `ServiceFiles`/`AgentFiles`) di-generate
   Heat OTOMATIS di dalam build (item `HarvestDirectory` di `.wixproj`,
   lihat "Catatan heat" di bawah). Tidak ada langkah heat terpisah.
3. Upload `.msi` + checksum SHA-256 sebagai artifact, lalu dilampirkan
   ke GitHub Release saat tag `v*`.

### Manual di Windows (fallback darurat)

```powershell
# Dari root repo, di PowerShell (Windows):
dotnet publish src/WorkPulse.Service -c Release -r win-x64 --self-contained `
  /p:Version=1.0.0 /p:AssemblyVersion=1.0.0 /p:FileVersion=1.0.0 `
  -o installer/WorkPulse/publish/service
dotnet publish src/WorkPulse.Agent -c Release -r win-x64 --self-contained `
  /p:Version=1.0.0 /p:AssemblyVersion=1.0.0 /p:FileVersion=1.0.0 `
  -o installer/WorkPulse/publish/agent

# TIDAK perlu `dotnet tool install wix` dan TIDAK ADA perintah `wix heat`:
# harvesting jalan otomatis di dalam `dotnet build` (HarvestDirectory).
dotnet build installer/WorkPulse/WorkPulse.wixproj `
  -p:WorkPulseVersion=1.0.0 `
  -p:PublishServiceDir="$PWD\installer\WorkPulse\publish\service" `
  -p:PublishAgentDir="$PWD\installer\WorkPulse\publish\agent"
```

## Layout instalasi

| Lokasi | Isi |
|---|---|
| `C:\Program Files\WorkPulse\WorkPulseService.exe` + runtime Service | Service + file-file publish Service (self-contained), KeyPath = exe |
| `C:\Program Files\WorkPulse\Agent\WorkPulseAgent.exe` + runtime Agent | Agent di subdirektori sendiri, publish self-contained terpisah |
| `C:\Program Files\WorkPulse\appsettings.json` | Config default — `Permanent` + `NeverOverwrite` (identitas PC bertahan melewati upgrade DAN uninstall) |
| `C:\ProgramData\WorkPulse\Data\` | JSONL (dibuat Service saat jalan; bukan payload MSI) |
| `C:\ProgramData\WorkPulse\Auth\token.dat` | Token DPAPI (dibuat saat enroll; bukan payload MSI) |
| `C:\ProgramData\WorkPulse\Updates\` | Paket update + backup rollback (bukan payload MSI) |

Service terdaftar sebagai `WorkPulseService` (start otomatis, LocalSystem).
Uninstall: Service di-stop + dihapus, semua file di
`C:\Program Files\WorkPulse\` dihapus **kecuali** `appsettings.json`
(Permanent — disengaja, lihat `Config.wxs`), dan
`C:\ProgramData\WorkPulse\` dihapus **beserta seluruh isinya**
(JSONL, token, cursor, paket update) — uninstall bersih total.
Pengecualian: **upgrade** MSI-ke-MSI tidak menghapus folder data
(kondisi `NOT UPGRADINGPRODUCTCODE`), jadi identitas PC dan histori
bertahan melewati upgrade; data hanya hilang saat uninstall murni.

## Upgrade dan migrasi

- **Upgrade MSI-ke-MSI** (mis. 1.0.0 → 1.0.1): instal MSI baru di atas
  yang lama; identitas PC (`appsettings.json`, token DPAPI, JSONL,
  cursor) bertahan.
- **Migrasi dari pra-rilis 1.0.44–1.0.48 ke 1.0.0:** uninstall dulu
  versi pra-rilisnya, lalu instal MSI 1.0.0. Windows Installer menolak
  "downgrade" numerik (1.0.0 < 1.0.44), jadi upgrade langsung tidak
  bisa. Sesudah 1.0.0 terpasang, update berikutnya berjalan lewat
  server seperti biasa.

## Catatan heat

- Daftar file publish (`ServiceFiles` / `AgentFiles`) di-generate Heat
  OTOMATIS saat `dotnet build`, dari item `HarvestDirectory` di
  `.wixproj` (paket `WixToolset.Heat` 5.0.2). File `.wxs` hasil generate
  dibuat di `obj/` selama build dan **tidak di-commit** (entri
  `ServiceFiles.wxs` / `AgentFiles.wxs` di `.gitignore` adalah
  pengaman). Publish self-contained berisi ratusan file; menulis
  daftarnya dengan tangan pasti basi.
- **Di WiX v4/v5 TIDAK ADA subcommand `wix heat`.** Heat v4/v5 hanya
  jalan sebagai task MSBuild lewat paket `WixToolset.Heat` +
  `HarvestDirectory`.
- Transform `heat-exclude-exe.xsl` dipakai di **kedua** harvest
  (metadata `Transforms` di `HarvestDirectory`): ia menghapus Component
  yang berisi `WorkPulseService.exe` atau `WorkPulseAgent.exe` dari
  output heat, karena kedua exe itu KeyPath di komponen hand-authored
  (`Service.wxs` untuk Service; `Agent.wxs` untuk Agent) dan satu file
  tidak boleh terdaftar di dua komponen.
- `HarvestDirectory` memakai `DirectoryRefId` yang sesuai: Service →
  grup `ServiceFiles`, direktori `INSTALLFOLDER`; Agent → grup
  `AgentFiles`, direktori `AgentFolder`. `SuppressRootDirectory=true`
  WAJIB: tanpa ini heat membuat subdirektori `service/` / `agent/` di
  bawah folder target, padahal file publish harus langsung di folder
  itu. `PreprocessorVariable` membuat Source file hasil generate
  memakai `$(var.PublishServiceDir)` / `$(var.PublishAgentDir)`, sama
  seperti komponen hand-authored.
