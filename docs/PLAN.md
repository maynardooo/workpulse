# PLAN — Milestone 3: Ekstensi Browser (Tugas 3)

## 1. Tujuan dan Status

Membangun ekstensi Manifest V3 Chrome/Edge dan WebExtension Firefox yang mengirim
URL lengkap tab aktif serta sinyal streaming Google Meet ke Agen melalui native
messaging. Milestone ini mencakup native host, transport browser-host → Agen,
cache state, integrasi observasi, dan test; jalur Agen → Service → JSON tetap
Tugas 6.

**Status:** implementasi dan verifikasi otomatis lokal selesai pada cabang
`feature/milestone-3-browser-extension`. Build/test Debug dan Release serta test
JavaScript lulus. DoD Tugas 3 **belum dinyatakan selesai**: menunggu CI remote
setelah push yang disetujui dan checklist browser Windows nyata pada
`docs/DEVELOPMENT-BROWSER.md`. JSON v1 tetap final dan tidak berubah.

Dokumen acuan: dokumen Rencana & Eksekusi bagian 4, 5, dan 8 Tugas 3;
`docs/SRS.md`; `docs/ARCHITECTURE.md`; `docs/BROWSER-IPC.md`; serta
`docs/JSON-SCHEMA.md`.

## 2. Keputusan Desain

- Cabang dibuat dari `4676fda` (`feature/milestone-2-core-storage`), bukan `main`
  (`586dc4d`), karena tiga commit Milestone 2 belum di-merge dan menjadi dependensi.
- Gunakan `runtime.connectNative` dengan port persisten. Browser meluncurkan
  `MonitorAgent.NativeHost`, adapter terpisah yang meneruskan pesan ke satu proses
  Agen melalui named pipe per-SID dengan `CurrentUserOnly`.
- Pesan protokol v1 adalah full snapshot berversi, ber-ID sesi, dan ber-sequence;
  bukan antrean delta historis. Snapshot terbaru disimpan di `storage.session` dan
  dikirim ulang setelah reconnect. Tidak ada klaim zero data loss.
- Framing UTF-8 JSON memakai panjang 32-bit little-endian dan batas 1 MiB. Stdout
  native host hanya untuk protokol; diagnostik ke stderr/log tanpa payload URL.
- Agen memberi timestamp saat sampling dan memakai TTL berbasis elapsed time.
  Timestamp browser hanya diagnostik. State kedaluwarsa tidak dipakai.
- URL aktif hanya dipakai jika nama proses foreground cocok dengan browser pada
  pesan. Bila tidak cocok/tidak segar, observasi jatuh ke aplikasi Win32 biasa.
- Deteksi Meet dibatasi ke top-level `https://meet.google.com/*`. MAIN-world
  observer membaca metadata `RTCPeerConnection.getStats()` melalui jembatan
  isolated world; kenaikan byte/paket `outbound-rtp` audio/video menjadi sinyal
  streaming. `tab.audible` tidak dipakai. Tidak ada isi media/percakapan.
- Minimum Chrome/Edge 111 dan Firefox 128 untuk `content_scripts.world: MAIN`.
- Satu observasi JSON v1 hanya punya satu activity utama. Prioritas sinyal rapat:
  Zoom spesifik, Meet spesifik, lalu Capability Access Manager umum. Durasi rapat
  adalah irisan waktu, bukan penjumlahan antar-sumber.
- Tidak ada package runtime pihak ketiga baru. Test JavaScript memakai
  `node:test`; test C# memakai xUnit yang sudah digunakan.
- Force-install/policy, manifest registry produksi, path final, dan ID publik final
  disiapkan installer Tugas 8. Milestone 3 hanya menyediakan template/petunjuk dev.
- Mode debug opt-in hanya pada build Debug dan menulis ke
  `%LOCALAPPDATA%\MonitoringKantor\Debug`; Release tidak menulis dari Agen.
- Folder produksi tetap `C:\ProgramData\MonitoringKantor\Data\`. Installer Tugas 8
  membuat ACL admin-only; Milestone 2 tidak mengklaim ACL selesai.

## 3. Perubahan Berkas/Proyek Setelah Disetujui

### Baru

- `src/MonitoringKantor.Browser/`: DTO protocol v1, serializer/validator, framing,
  state cache, TTL/elapsed clock, dan abstraksi transport yang testable.
- `src/MonitorAgent.NativeHost/`: executable native messaging, pipe client,
  heartbeat/ping, reconnect dengan bounded backoff, dan diagnostik stderr.
- `tests/MonitoringKantor.Browser.Tests/`: test kontrak, framing, cache, concurrency,
  malformed input, cancellation, dan reconnect.
- `src/Extension/shared/`: logika tab/native port/snapshot dan pelacak statistik
  WebRTC murni; `chrome/`, `edge/`, dan `firefox/` menjadi varian tipis.
- Content script MAIN-world dan isolated-world bridge khusus Meet.
- Template host manifest per browser serta petunjuk registrasi development.
- `tests/Extension.Tests/`: test JavaScript `node:test` dengan fake API browser.
- `docs/BROWSER-IPC.md`: kontrak protocol v1 (ditulis pada tahap desain).

### Diubah

- `monitoring-kantor.sln`: tambahkan library/native host/test Milestone 3.
- `src/MonitorAgent/`: pipe server per-SID, penerima snapshot, cache, komposisi
  foreground/URL/Meet, serta receiver pada Debug/Release. Release hanya menerima
  dan memvalidasi transport; pelaporan produksi tetap menunggu Tugas 6.
- `tests/MonitorAgent.Tests/`: fake cache/clock/collector untuk pemetaan browser,
  fallback, prioritas rapat, privasi, dan shutdown.
- `.github/workflows/ci.yml`: tambahkan cabang Milestone 3 dan job JavaScript.
- `README.md`/`CATATAN.md`: petunjuk build/uji serta status hasil implementasi.

`docs/JSON-SCHEMA.md` dan contoh v1 tidak diubah. Tidak ada perubahan Service,
storage, atau domain yang diperlukan selain komposisi field observasi yang tersedia.

## 4. CI Wajib

Tambahkan push trigger `feature/milestone-3-browser-extension` dan pertahankan PR
ke `main`. Job .NET tetap memakai matrix Debug/Release pada `windows-latest`:

```powershell
dotnet restore
dotnet build --no-restore --configuration ${{ matrix.configuration }}
dotnet test --no-build --configuration ${{ matrix.configuration }}
```

Job ekstensi menjalankan validasi manifest/package dan `node --test` dengan Node
LTS melalui `actions/setup-node`. Tidak ada `npm install` atau dependency runtime
baru. CI hanya menjadi hijau setelah push yang disetujui; tahap desain tidak push.

## 5. Langkah Implementasi Setelah Persetujuan

1. Pengguna mengubah Reasoning Effort ke **Medium**. Pastikan cabang tetap dari
   `4676fda` + commit dokumentasi dan working tree bersih.
2. Tambahkan `MonitoringKantor.Browser` dan test DTO/framing/validasi/cache. Jalankan
   test modul sebelum menambahkan adapter OS.
3. Implementasikan `MonitorAgent.NativeHost` dan pipe server Agen dengan multi-client,
   heartbeat, backoff, cancellation, serta error berkonteks. Uji dengan stream/pipe
   fake dan in-memory; jangan menulis JSON produksi dari Agen.
4. Bangun shared extension logic dan tiga varian browser. Implementasikan event tab,
   full snapshot, native port, `storage.session`, ping/reconnect, serta test JS.
5. Implementasikan MAIN-world Meet observer dan isolated bridge. Uji state tracker
   dengan fake `getStats`: baseline, counter naik/tetap/reset, stale, close, dan error.
6. Komposisikan cache dengan `WindowsMonitoringCollector` dan mode debug Agen.
   Tambahkan test foreground match/mismatch, TTL, prioritas rapat, fallback, privasi,
   dan regresi rollover/agregat Core.
7. Sediakan template manifest dan petunjuk registrasi dev dengan ID/path eksplisit.
   Jangan menambahkan installer, force-install, atau konfigurasi produksi palsu.
8. Tambahkan CI cabang/job JS dan perbarui README/CATATAN. Jalankan build/test Debug
   dan Release memakai `~/.dotnet/dotnet`, lalu `node --test`.
9. Commit tiap langkah logis dengan Conventional Commits. Jangan push tanpa
   persetujuan. Setelah push disetujui, periksa semua job CI hingga hijau.
10. Sediakan checklist uji Windows dan hentikan milestone untuk verifikasi manusia.
    Jangan menyatakan DoD Tugas 3 selesai sebelum hasil browser nyata diterima.

## 6. Verifikasi dan Definisi Selesai

### Otomatis

- Semua test Milestone 2 tetap lulus; JSON v1/example tidak berubah.
- Test protocol mencakup fragmentasi, multi-frame, UTF-8, 1 MiB, EOF parsial,
  malformed data, versi/sequence, multi-client, heartbeat, TTL, dan cancellation.
- Test JS mencakup semua event tab, null/clear state, coalescing, reconnect, dan
  statistik outbound RTP. Tidak ada klaim deteksi dari `audible` saja.
- Test Agen membuktikan browser/foreground mapping, fallback tanpa URL lama,
  prioritas rapat, timestamp Agen, privasi, dan graceful shutdown.
- Build/test Debug dan Release lulus lokal dan CI Windows; test ekstensi juga hijau.

### Manual pada PC Windows (wajib untuk DoD Tugas 3)

- Chrome, Edge, dan Firefox: buka/ganti/navigasikan tab dengan query + fragment dan
  pastikan Agen debug menerima URL lengkap, judul, serta nama browser yang benar.
- Buka Meet nyata: baseline tanpa streaming tidak aktif; pengiriman audio/video
  terdeteksi; berhenti/menutup tab menghapus sinyal; idle tetap dikecualikan selama
  sinyal segar. Uji Meet di background dan pastikan tidak ada durasi ganda.
- Matikan/hidupkan Agen atau putuskan host: state lama kedaluwarsa dan snapshot
  terbaru pulih setelah reconnect. Tidak ada proses collector Agen tambahan.
- Uji mode privat dan pastikan URL/judul tidak muncul pada snapshot JSON debug.

Uji manual tidak mencakup force-install/ACL (Tugas 8) atau laporan Service (Tugas 6).

## 7. Risiko dan Mitigasi

- **Perubahan internal Meet/API browser:** origin dibatasi, observer gagal menjadi
  tidak tersedia, statistik diuji dengan fake, dan uji nyata tiga browser wajib.
- **MAIN-world observer mengganggu halaman:** forwarding API harus transparan,
  tidak membaca konten, dan kegagalan diberi diagnostik tanpa menelan error.
- **URL salah profil/foreground:** kunci browser + freshness + foreground matching;
  multi-profile dinyatakan di luar cakupan, bukan ditebak.
- **Rapat terjebak aktif:** freshness pengukuran 20 detik, snapshot TTL 45 detik,
  cache kosong saat restart, dan full-state clear pada tab close.
- **Service worker/host berhenti:** port persisten, ping 15 detik, bounded backoff,
  `storage.session`, serta resync penuh; tidak ada jaminan untuk event saat offline.
- **Kebocoran data lewat log:** jangan log payload URL/title; sanitizer Core tetap
  menjadi batas sebelum agregasi dan output.
- **M3 bercampur dengan Tugas 6/8:** review diff harus menolak pipe Agen → Service,
  penulisan Service/JSON produksi, installer, ACL, dan force-install.

## 8. Batas yang Tidak Dikerjakan

Named Pipe Agen → Service, Service lifecycle penuh, peluncuran/pengawasan Agen,
pengamanan jam monotonic, retensi file, installer/ACL, auto-restart, force-install,
Remote Desktop/multi-user, beberapa profil browser yang ambigu, incognito/private
browsing, antivirus, zero data loss, dan jaminan remote media diterima.

## 9. Git dan Persetujuan

Cabang Milestone 3 adalah `feature/milestone-3-browser-extension`, dibuat dari
`4676fda`. Tahap desain menghasilkan commit `docs:`; implementasi kemudian disetujui
pengguna dan dikerjakan dengan Reasoning Effort **Medium**. Tidak ada push tanpa
persetujuan. Saat PR, merge Milestone 2 lebih dahulu atau gunakan stacked PR;
retarget PR Milestone 3 ke `main` setelah Milestone 2 ter-merge.

