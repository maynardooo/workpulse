# PLAN — Milestone 2: Core Domain & Storage

## 1. Tujuan

Mengimplementasikan Tugas 2 berdasarkan dokumen Rencana & Eksekusi dan JSON v1:
Core domain, aggregator, storage JSON harian, rollover tengah malam, collector
Windows, mode debug Agen sementara, dan unit test xUnit.

`activity_logger.py` tidak tersedia. Implementasi bukan port literal dan DoD tidak
lagi membandingkan output dengan Python. Uji manual Windows **ditunda serta bukan
syarat selesai Milestone 2**.

Dokumen acuan yang disetujui: `docs/SRS.md`, `docs/ARCHITECTURE.md`, dan
`docs/JSON-SCHEMA.md`. Rencana ini menggantikan rencana finalisasi JSON Milestone 1.

**Status pelaksanaan:** implementasi dan verifikasi lokal selesai pada Debug dan
Release. Push branch serta verifikasi CI remote menunggu persetujuan pengguna.

## 2. Keputusan Desain

- Library `MonitoringKantor.Core` berisi business logic platform-neutral; Win32,
  registry, dan filesystem konkret berada di adapter.
- Summary dihitung dari periode final sehingga detail dan agregat tidak berbeda;
  `DailyReportValidator` menjadi satu-satunya validator invariant laporan.
- `MonitoringOptions.IdleThresholdMinutes` berdefault 15 dan harus positif; mode
  debug dapat menimpanya dengan `--idle-threshold-minutes <menit>`.
- State/activity dipotong pada setiap midnight lokal; hari lengkap berjumlah 86400
  detik dan tidak mengarang periode masa depan saat proses berhenti.
- Writer memvalidasi laporan, memakai `System.Text.Json`, atomic temp-file replace,
  `SemaphoreSlim`, dan `CancellationToken`.
- Privasi menghapus judul/URL/dokumen sebelum agregasi; agregat URL/dokumen kosong.
- Mode debug opt-in hanya pada build Debug dan menulis ke
  `%LOCALAPPDATA%\MonitoringKantor\Debug`; Release tidak menulis dari Agen.
- Folder produksi tetap `C:\ProgramData\MonitoringKantor\Data\`. Installer Tugas 8
  membuat ACL admin-only; Milestone 2 tidak mengklaim ACL selesai.
- Tidak ada package pihak ketiga baru dan tidak ada perubahan kontrak JSON v1.

## 3. Perubahan Berkas/Proyek

### Baru

- `src/MonitoringKantor.Core/MonitoringKantor.Core.csproj`
- Domain: tipe monitoring, observasi, periode, laporan, factory/aggregator, dan
  `DailyReportValidator`.
- Collection: interface collector/clock dan `MonitoringCoordinator`.
- Storage: serializer, interface store, validator, dan writer atomik.
- `tests/MonitoringKantor.Core.Tests/` beserta test domain/storage/rollover.

### Diubah

- `monitoring-kantor.sln`: tambahkan Core dan Core.Tests.
- `src/MonitorAgent/`: adapter Win32/registry/Office dan mode debug opt-in.
- `src/MonitorService/`: referensi Core saja; tanpa integrasi Service penuh.
- `tests/MonitorAgent.Tests/`: test parser/adapter murni dengan fake boundary.
- `.github/workflows/ci.yml`: trigger branch dan matrix konfigurasi.
- `README.md`/`CATATAN.md`: hapus status placeholder/TODO port Python yang usang
  dan catat hasil verifikasi setelah implementasi.

`docs/JSON-SCHEMA.md` dan contoh v1 tidak diubah kecuali ditemukan ketidaksesuaian;
perubahan kontrak memerlukan persetujuan terpisah.

## 4. CI Wajib

Ubah trigger push agar mencakup:

```yaml
push:
  branches:
    - main
    - feature/milestone-2-core-storage
```

Pull request ke `main` tetap memicu CI. Gunakan matrix:

```yaml
strategy:
  matrix:
    configuration: [Debug, Release]
```

Restore sekali per job matrix, lalu build dan test dengan konfigurasi yang sama:

```powershell
dotnet restore
dotnet build --no-restore --configuration ${{ matrix.configuration }}
dotnet test --no-build --configuration ${{ matrix.configuration }}
```

Kedua job wajib lulus pada `windows-latest`. Debug memastikan mode sementara
terkompilasi; Release memastikan produksi tetap valid tanpa mode tersebut.

## 5. Langkah Implementasi Setelah Persetujuan

1. Buat branch `feature/milestone-2-core-storage` dari `main`; pastikan status awal
   hanya berisi perubahan dokumen desain yang telah disetujui.
2. Commit dokumentasi secara terpisah dengan Conventional Commit `docs:`.
3. Tambahkan Core dan Core.Tests ke solution. Implementasikan immutable domain,
   validasi periode, factory/agregat, dan aturan privasi; jalankan test modul.
4. Implementasikan coordinator dan rollover berbasis clock/timezone eksplisit;
   tambahkan test transisi serta multi-day rollover lalu jalankan test.
5. Implementasikan serializer dan writer atomik; test round-trip contoh v1,
   concurrency, cancellation, cleanup, dan error I/O lalu jalankan test.
6. Tambahkan adapter Windows dan parser Office pada Agen. Tambahkan mode debug
   opt-in dengan conditional compilation tanpa menarik IPC/Service ke milestone ini.
7. Terapkan trigger branch dan matrix Debug/Release pada workflow CI. Pastikan
   mode debug tidak tersedia pada Release melalui test/build.
8. Perbarui README/CATATAN yang usang. Jalankan `dotnet build` dan `dotnet test`
   untuk Debug dan Release bila SDK tersedia; saat ini `dotnet` tidak tersedia di
   lingkungan Linux ini.
9. Commit tiap langkah logis. Jangan push tanpa persetujuan pengguna. Setelah push
   disetujui, verifikasi kedua job CI branch hingga hijau dan laporkan hasilnya.
10. Berhenti setelah DoD otomatis terpenuhi dan minta konfirmasi sebelum Milestone 3.

Sebelum fase coding, pengguna perlu mengubah Reasoning Effort ke **Medium** melalui
dropdown model sesuai aturan proyek.

## 6. Verifikasi dan DoD

- Semua test domain, agregasi, privasi, rollover, serializer, dan writer lulus.
- Contoh JSON v1 dapat dibaca/ditulis tanpa mengubah field atau merusak total.
- State kontinu 86400 detik, activity hanya dalam active, dan rapat tidak dihitung
  ganda; observasi lintas beberapa hari dipotong pada setiap midnight.
- Tidak ada periode nol/negatif, penulisan parsial, race writer, atau catch kosong.
- Build dan test CI Windows lulus pada **Debug dan Release**, termasuk push ke
  `feature/milestone-2-core-storage`.
- Mode debug hanya tersedia pada Debug; output produksi tetap tanggung jawab Service.
- Tidak ada klaim port Python, zero data loss, ACL installer, IPC, atau uji manual.

Uji manual PC Windows bukan penghambat penyelesaian Milestone 2 dan akan dilakukan
pengguna setelah aplikasi jadi.

## 7. Risiko dan Mitigasi

- **Interpretasi tanpa sumber Python:** gunakan JSON v1 sebagai oracle dan test contoh
  resmi; dokumentasikan bahwa kesetaraan Python tidak dapat diverifikasi.
- **Rollover menggandakan/menghilangkan waktu:** satu koordinator memotong state dan
  activity pada batas yang sama; test multi-day dan exact-midnight.
- **Data privat bocor lewat agregat:** sanitasi sebelum factory/agregasi, bukan hanya
  pada serializer; test field detail dan summary.
- **File rusak karena crash/parallel write:** temp file pada volume sama, flush,
  atomic replace, dan semaphore. Zero data loss tetap di luar cakupan sampai Tugas 7.
- **Mode debug menjadi jalur produksi:** conditional compilation, opt-in CLI, path
  `%LOCALAPPDATA%`, test Release, dan penghapusan setelah Tugas 6.
- **CI hanya menguji sebagian:** trigger eksplisit branch fitur dan matrix wajib
  Debug/Release; periksa kedua hasil sebelum menyatakan milestone selesai.
- **ACL dianggap selesai terlalu dini:** pisahkan writer dari installer dan jadwalkan
  test akun pegawai biasa pada Tugas 8.

## 8. Batas yang Tidak Dikerjakan

Named Pipe, native messaging nyata, ekstensi browser, Service lifecycle penuh,
peluncuran/pengawasan Agen, pengamanan monotonic terhadap perubahan jam, retensi file,
ACL installer, auto-restart, force-install ekstensi, Remote Desktop/multi-user,
antivirus, dan uji manual Windows.

