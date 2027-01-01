# Changelog

Semua perubahan penting pada proyek ini dicatat di sini.

Format mengikuti [Keep a Changelog](https://keepachangelog.com/id/1.1.0/),
dan proyek ini mengikuti [Semantic Versioning](https://semver.org/lang/id/).

## [Unreleased]

### Diubah

- Judul bagian "Instalasi cepat" di README diganti "Cara Memasang",
  kata yang lebih umum dipakai.
- Situs dokumentasi memakai tema Banua Wuhu yang sama dengan dashboard
  (laut indigo, biru, bara, buih, font Inter, logo pulse).
- Dokumentasi tidak lagi memakai tanda pisah panjang; diganti koma,
  titik dua, atau tanda hubung biasa.
- Screenshot dashboard di README memakai data demo aktif (PC aktif,
  idle, dan terkunci, grafik produktif per jam terisi), menggantikan
  tangkapan lama yang semua PC-nya mati dan skornya 0%.

## [1.0.0] - 2027-01-01

Rilis publik pertama WorkPulse.

### Keamanan

- Paket update Agent wajib bertanda tangan ECDSA P-256 (kunci publik terpin
  di Service + server, kunci privat offline); paket tak bertanda tangan /
  diubah / diputar ulang ditolak WP-UPD-012. Rollback memakai paket
  rollback bertanda tangan ber-sequence lebih tinggi.

### Ditambahkan

**Client Windows (Service + Agent)**

- Windows Service (`WorkPulseService`, Session 0, SYSTEM) menyala
  otomatis saat boot, mencatat login/logout/lock/unlock, menyalakan
  Agent di sesi pegawai dan menyalakannya lagi bila ditutup paksa;
  hanya Service yang menulis file JSON.
- Agent sesi pegawai mencatat aplikasi foreground, idle (default
  3 menit), dan nama dokumen Word/Excel/PowerPoint; mengirim data ke
  Service lewat Named Pipe ber-ACL.
- State machine 6 keadaan (`boot_login_screen`, `desktop_idle`,
  `active_app`, `locked`, `sleep_hibernate`, `shutdown`) dengan
  debounce 2 detik; interval terbuka dipecah tiap 15 menit agar sesi
  pasif tetap tercatat.
- Penanganan sleep/hibernate/shutdown yang benar: interval terakhir
  ditutup saat Service berhenti, marker shutdown ditulis, dan keadaan
  lock-tidur-lock tidak lagi macet.
- Watchdog Agent + hard fallback Service: restart otomatis bila Agent
  hang/crash, tanpa batas percobaan yang menyerah diam-diam.
- Antrean offline: transisi yang belum terkirim disimpan dan dikirim
  ulang; pengiriman memakai ack jujur (tanpa data hilang diam-diam).
- Uploader JSONL ke server (di dalam Service) + discovery LAN: client
  mengumumkan diri lewat UDP broadcast tiap 60 detik (port 5198).
- Live state: Service mengirim status saat ini ke server tiap
  2 detik.
- Sinkronisasi jam (TimeSync): Agent membandingkan jam lokal dengan
  jam server dan menyesuaikannya secara otomatis bila selisih melewati
  ambang (default 60 detik, dapat diubah admin). Teruji di PC Windows
  nyata: jam yang dimajukan 5 menit dikoreksi kembali dalam ~1,6 detik.
- Pembaruan Agent jarak jauh dari server (manifest + endpoint paket):
  Agent baru diunduh dan dipasang otomatis; bila gagal, kembali ke
  Agent lama secara otomatis.

**Server (Linux, Docker)**

- ASP.NET Core satu container (API + dashboard): ingest JSONL per
  client, endpoint baca (`/clients`, `/live`, `/timeline`, `/latest`),
  dan rebuild SQLite read-model dari JSONL saat startup (tahan
  terhadap baris data yang rusak).
- Dashboard web langsung dari server (`/`): Dashboard live, Laporan,
  PC & Agent, dan Pengaturan; polling 2 detik.
- Autentikasi admin: sesi cookie HttpOnly 7 hari, rate limit login
  (5 gagal per IP per 15 menit), CSRF di semua POST pengubah state,
  header keamanan, dan anti-cache sesudah logout.
- Akun admin di database (hash PBKDF2 ber-salt): ganti kata sandi dan
  buat akun dari dashboard; login lama via hash SHA-256 env tetap
  didukung sampai kata sandi diganti.
- Admin utama: satu akun Admin utama; transfer peran, reset kata
  sandi akun lain, dan penghapusan akun dibatasi untuk Admin utama;
  set-main wajib konfirmasi kata sandi Admin utama.
- Pendaftaran PC baru via kode pairing 6 digit (dengan rate limit
  per-IP) atau via token dari dashboard; token client hanya disimpan
  sebagai hash SHA-256, dapat dirotasi dan dicabut tanpa restart.
- Hapus koneksi PC dari dashboard (dengan konfirmasi nama PC dan
  jejak audit).
- Zona waktu server: deteksi zona lokal otomatis + override dari
  dashboard (tanpa restart); container mengikuti zona waktu host
  lewat mount `/etc/localtime`.
- Selisih jam per PC: server menerima dan menampilkan offset jam
  tiap PC beserta penanda bila melewati ambang.
- Daftar pengecualian privasi: aplikasi/situs yang tidak dicatat
  sama sekali (perbankan, kesehatan, pesan pribadi), ditegakkan di
  client dan di server; daftar dapat diubah tanpa restart.
- Retensi otomatis 90 hari: data lebih lama dari 90 hari dihapus dari
  JSONL dan SQLite oleh background service harian.
- Rate limit ingest + live (429 bila melampaui batas).
- Backup terjadwal harian + skrip backup/restore manual (verifikasi
  integritas SQLite), rollback server berbasis tag image, dan
  HEALTHCHECK container.
- Upload update Agent lewat dashboard (Agent saja): Unggah →
  Verifikasi (SHA-256) → Update Now; paket lama tetap tersimpan di
  server (lihat batasan rollback di bawah). Verifikasi gagal
  menampilkan "SHA 256 Gagal, keamanan file diragukan" dan
  Update Now tetap mati.
- Check-for-updates server via GHCR (di Pengaturan, terpisah dari cek
  Agent): server meminta token anonim lalu daftar tag, membandingkan
  tag stabil tertinggi dengan versi yang sedang jalan; bila ghcr.io
  tidak terjangkau, jawab jelas tidak bisa mengecek.

**Dashboard & Laporan**

- Logo pulse WorkPulse sebagai favicon semua halaman dashboard
  dan logo di README.

- Tema visual final (gelap, satu layar 1920x1080, font Inter lokal):
  Dashboard, Laporan, Detail PC, PC & Agent, Pengaturan, dan halaman
  login, termasuk tampilan satu kolom untuk HP.
- Laporan harian: daftar aktivitas harian per PC, status "Banyak
  tidak aktif" (ambang 2 jam / 30%), kategori Produktif/Tidak
  produktif, dan unduh CSV (dengan sanitasi formula).
- Detail PC: kartu Jam PC (selisih jam vs server + ambang),
  timeline, dan grafik aktivitas per jam.
- Pengaturan: kartu Zona waktu server, Akun Admin, token
  enrollment, aturan pengecualian, dan audit.
- Katalog kode error `WP-<AREA>-<NNN>` (166 kode) untuk diagnosis.

**Instalasi**

- Client: installer MSI (WiX 5), Service + Agent self-contained
  .NET 10, upgrade MSI-ke-MSI; identitas PC bertahan melewati
  upgrade, sedangkan uninstall menghapus bersih
  `C:\ProgramData\WorkPulse` beserta isinya.
- Server: satu file `docker-compose.yml` (image dari
  GitHub Container Registry, `network_mode: host` untuk discovery
  LAN; `.env` sepenuhnya opsional).

### Diubah

- Label login dan penyiapan awal kini "Username" dan "Password";
  placeholder "Kosongkan untuk admin" dihapus.

**Instalasi server ala Immich**

- Server kini dipasang dalam 3 langkah: taruh `docker-compose.yml`
  di folder → `docker compose up -d` → buka browser dan buat akun
  admin sendiri di form setup (sekali saja).
- `WORKPULSE_ADMIN_PASSWORD_HASH` tidak lagi wajib (fail-closed
  dihapus): server tetap start tanpa hash; bila hash valid diset,
  login legacy tetap jalan (back-compat install lama).
- Tidak ada lagi kata sandi awal: konstanta `DefaultInitialPassword`
  dan seed `ADMIN_INITIAL_PASSWORD` dihapus; `GET /login/first-login`
  kini hanya menjawab `{needs_setup}` dan `POST /login/setup`
  membuat akun admin pertama (409 bila sudah ada akun).
- `.env` sepenuhnya opsional; folder `data` + `tokens` dan file
  `tokens.json` dibuat server sendiri saat start; di Docker,
  `entrypoint.sh` menyiapkan kepemilikan folder bind-mount sebelum
  drop ke user `workpulse`.
- Tag image `:1.0.0` dipakai apa adanya, tanpa pin digest manual.

### Diperbaiki

- Unggah paket update Agent di atas 30 MB tidak lagi gagal 500: batas body
  Kestrel dinaikkan khusus endpoint unggah (batas file 100 MB tetap berlaku).
- Install MSI di atas instalasi lama tidak lagi menghasilkan dua entri
  WorkPulse di daftar uninstall Windows: `AllowSameVersionUpgrades`
  diaktifkan, karena semua MSI prerelease memakai versi 1.0.0 yang sama
  sehingga sebelumnya terpasang berdampingan, bukan meng-upgrade.
- Dashboard kini menampilkan versi Agent yang benar sesudah update:
  `agent_version` dibaca dari FileVersion executable Agent, bukan versi
  assembly Service yang tidak ikut berganti saat update Agent.

- Tes flaky distabilkan: snapshot ber-lock untuk handler/logger tes
  (LiveState, Discovery), interval discovery tes 1 detik, pembacaan
  exe Agent tahan transient saat penukaran file, batas waktu polling
  pipe berbasis waktu, dan timeout async tes 5 → 30 detik. Tanggal
  uploader kini selalu InvariantCulture (nama berkas, URL ingest,
  kunci cursor) agar tidak bergeser di kultur kalender non-Gregorian.
- Bug trial bersih rc1: nama PC hasil pairing kini tampil di dashboard
  (sebelumnya "PC belum bernama"); kartu Jam PC kini terisi dari
  `/clients/agents` dengan ambang default 60 detik (sebelumnya semua
  "Belum diketahui" dan ambang tampil 5 menit); template
  `docker-compose.yml` tidak lagi me-mount `/etc/timezone` yang tidak
  ada di semua host; uninstall MSI menghapus bersih
  `C:\ProgramData\WorkPulse` beserta isinya (upgrade tetap aman).

- Akurasi pencatatan: 7 temuan (transisi pertama bertimestamp basi,
  kebocoran handle proses, lock screen, deteksi layar kunci, pipe
  fail-closed) diperbaiki.
- Interval yang tumpang tindih batas hari kini dikembalikan dengan
  benar di timeline dan status terbaru; interval harian dipotong
  pada batas hari.
- Judul jendela tidak lagi tercatat di log plaintext client.
- CSV kategori `[object Object]` dan redirect 401 di PC & Agent
  diperbaiki; guard in-flight pada polling dashboard.
- MSI 1.0.42 yang cacat (cabinet tidak ter-embed) diperbaiki dengan
  `EmbedCab=yes`.
- Dependensi: SQLitePCLRaw.bundle_e_sqlite3 3.0.3 (CVE-2025-6965),
  System.Text.Json 8.0.5 (CVE-2024-43485); seluruh proyek pindah
  dari .NET 8 ke .NET 10.

### Batasan yang diketahui

- Server tanpa TLS, hanya untuk LAN / jaringan privat; jangan
  expose ke internet.
- MSI dan binari belum ditandatangani (code signing).
- Ekstensi browser tidak termasuk dalam rilis ini (tidak dipakai dan
  kodenya dihapus dari repo).
- Rollback manual Agent lewat dashboard memakai paket rollback bertanda
  tangan ber-sequence lebih tinggi dari paket yang terpasang; paket
  ber-sequence lebih rendah atau sama ditolak (anti-replay). Untuk menarik
  Agent bermasalah, terbitkan paket perbaikan atau rollback baru
  ber-sequence lebih tinggi.
