# WorkPulse

<img src="docs/assets/logo.svg" alt="Logo WorkPulse" width="96" height="96">

[![Lisensi: MIT](https://img.shields.io/github/license/maynardooo/workpulse?style=flat-square&labelColor=161D42&color=5B7FFF)](LICENSE)
[![LinkedIn](https://img.shields.io/badge/LinkedIn-Adalbert%20Tiwa-0A66C2?style=flat-square&logo=linkedin&logoColor=white)](https://www.linkedin.com/in/adalbert-tiwa-29b140220)

> **Status: rilis `v1.0.0`.** Image server
> `ghcr.io/maynardooo/workpulse-server:1.0.0` dan MSI
> `WorkPulse-1.0.0-x64.msi` dari halaman Release `v1.0.0`.

WorkPulse mencatat aktivitas PC pegawai (Windows) sebagai interval,
aplikasi foreground, keadaan sesi, dan dokumen Office, lalu
mengirimkannya ke server Linux (Docker) yang menyimpan, menampilkan,
dan melaporkannya lewat dashboard web.

Tujuannya sederhana: **data menjelaskan apakah komputer dipakai
produktif atau tidak.** Aplikasi dikelompokkan produktif atau tidak
produktif, sehingga laporan menjawab "komputernya dipakai untuk kerja
atau bukan". Data ini adalah bukti untuk penilaian kinerja (SKP) oleh
atasan, bukan skor otomatis dan bukan temuan disiplin.

- Client Windows: Windows Service (Session 0) + Agent di sesi pegawai.
  Satu file JSONL per hari per PC adalah sumber kebenaran.
- Server Linux (Docker): menerima data, membangun read-model SQLite,
  menyajikan dashboard web.
- Tanpa screenshot. Tanpa driver kernel. Hanya untuk jaringan lokal
  (LAN) / privat, server tidak memakai TLS, jadi jangan expose ke
  internet.

![Dashboard web WorkPulse: skor produktif, PC aktif/idle/mati, grafik produktif per jam, aktivitas terakhir, dan daftar PC](docs/assets/dashboard.svg)

*Dashboard WorkPulse dengan data demo: ringkasan produktivitas,
status PC, dan aktivitas terakhir dalam satu halaman.*

## Instalasi cepat

**Server** (mesin Linux dengan Docker):

```bash
# 1. Salin docker-compose.yml ke folder install server.
# 2. Jalankan:
docker compose pull
docker compose up -d
# 3. Buka http://<IP-server>:5199/: pertama kali, buat akun admin
#    sendiri di form setup (sekali saja).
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

## Dokumentasi

Dokumentasi lengkap ada di situs docs (GitHub Pages):

- [Tutorial](docs/tutorials/index.md), mulai dari nol sampai server
  dan client pertama jalan.
- [Panduan](docs/how-to/index.md), tugas spesifik: update Agent lewat
  upload, ganti kata sandi, tambah PC, backup dan restore.
- [Penjelasan](docs/explanation/index.md), cara kerja WorkPulse,
  model data interval, keamanan dan privasi, keputusan desain.
- [Referensi](docs/reference/index.md), konfigurasi, endpoint, format
  manifest, format data, kode error.

[Changelog](CHANGELOG.md) · [Berkontribusi](CONTRIBUTING.md) ·
[Keamanan](SECURITY.md) · [Dukungan](SUPPORT.md)

## Batasan yang diketahui (v1.0.0)

- Server tanpa TLS, hanya untuk LAN / jaringan privat.
- MSI dan binari belum ditandatangani (code signing).
- Update server tidak lewat dashboard: server diperbarui dengan
  `docker compose pull` + `up -d` dari image GHCR; dashboard hanya
  memperbarui Agent.

## Lisensi

MIT, lihat [LICENSE](LICENSE).
