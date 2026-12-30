# WorkPulse

WorkPulse mencatat aktivitas PC pegawai (Windows) sebagai interval —
aplikasi foreground, keadaan sesi, dan dokumen Office — lalu
mengirimkannya ke server Linux (Docker) yang menyimpan, menampilkan,
dan melaporkannya lewat dashboard web.

Tujuannya sederhana: **data menjelaskan apakah komputer dipakai
produktif atau tidak.** Aplikasi dikelompokkan produktif atau tidak
produktif, sehingga laporan menjawab "komputernya dipakai untuk kerja
atau bukan". Data ini adalah bukti untuk penilaian kinerja (SKP) oleh
atasan — bukan skor otomatis dan bukan temuan disiplin.

- Client Windows: Windows Service (Session 0) + Agent di sesi pegawai.
  Satu file JSONL per hari per PC adalah sumber kebenaran.
- Server Linux (Docker): menerima data, membangun read-model SQLite,
  menyajikan dashboard web.
- Tanpa screenshot. Tanpa driver kernel. Hanya untuk jaringan lokal
  (LAN) / privat — server tidak memakai TLS, jadi jangan expose ke
  internet.

## Instalasi cepat

**Server** (mesin Linux dengan Docker):

```bash
# 1. Salin docker-compose.yml dan .env.example ke folder install server.
# 2. Salin .env.example menjadi .env, lalu isi:
#    WORKPULSE_ADMIN_PASSWORD_HASH=<sha256 hex 64 karakter dari kata sandi admin>
#    (wajib — tanpa ini server menolak start)
# 3. Buat folder data + tokens, lalu:
docker compose pull
docker compose up -d
# 4. Buka http://<IP-server>:5199/ — login pertama memakai akun admin
#    dan kata sandi awal, lalu wajib ganti kata sandi.
```

Panduan lengkap: [Tutorial: instalasi server](docs/tutorials/install-server.md).

**Client** (PC Windows):

1. Unduh `WorkPulse-1.0.0-x64.msi` dari halaman Release repo ini
   dan periksa SHA-256-nya dengan file `.sha256` yang menyertainya.
2. Instal sebagai administrator (klik dua kali, atau
   `msiexec /i WorkPulse-1.0.0-x64.msi /quiet /norestart`).
3. Daftarkan PC lewat kode pairing dari dashboard
   (Pengaturan → Pairing), lalu jalankan di PC sebagai administrator:
   `WorkPulseService.exe enroll --server-url http://<IP-server>:5199 --pc-name <nama-PC> --code <6 digit>`.

Panduan lengkap: [Tutorial: instalasi client pertama](docs/tutorials/install-client.md).

> **Migrasi dari pra-rilis 1.0.44–1.0.48:** instalasi pra-rilis harus
> di-uninstall dulu sebelum memasang MSI 1.0.0 (Windows Installer
> menolak "downgrade" numerik 1.0.44 → 1.0.0). Sesudah itu, update
> berikutnya berjalan lewat server seperti biasa.

## Dokumentasi

Dokumentasi lengkap ada di situs docs (GitHub Pages):

- [Tutorial](docs/tutorials/index.md) — mulai dari nol sampai server
  dan client pertama jalan.
- [Panduan](docs/how-to/index.md) — tugas spesifik: update Agent lewat
  upload, ganti kata sandi, tambah PC, backup dan restore.
- [Penjelasan](docs/explanation/index.md) — cara kerja WorkPulse,
  model data interval, keamanan dan privasi, keputusan desain.
- [Referensi](docs/reference/index.md) — konfigurasi, endpoint, format
  manifest, format data, kode error.

[Changelog](CHANGELOG.md) · [Berkontribusi](CONTRIBUTING.md) ·
[Keamanan](SECURITY.md) · [Dukungan](SUPPORT.md)

## Batasan yang diketahui (v1.0.0)

- Server tanpa TLS — hanya untuk LAN / jaringan privat.
- MSI dan binari belum ditandatangani (code signing).
- Update server tidak lewat dashboard: server diperbarui dengan
  `docker compose pull` + `up -d` dari image GHCR; dashboard hanya
  memperbarui Agent.

## Lisensi

MIT — lihat [LICENSE](LICENSE).
