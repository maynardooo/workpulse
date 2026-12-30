# Kebijakan Keamanan — WorkPulse

## Versi yang didukung

| Versi | Didukung |
|---|---|
| 1.0.x | Ya |
| < 1.0.0 (pra-rilis 1.0.44–1.0.48) | Tidak — perbarui ke 1.0.0 |

## Melaporkan kerentanan

Jangan laporkan kerentanan keamanan lewat issue publik. Gunakan
**GitHub Security Advisories** di repo ini (tab Security → Report a
vulnerability). Sertakan deskripsi, langkah reproduksi, dan dampak
yang diperkirakan. Laporan ditanggapi dan diperbaiki sesuai tingkat
keparahan; perbaikan dirilis sebagai patch `1.0.x` beserta catatan di
CHANGELOG.

## Batasan keamanan yang perlu diketahui

WorkPulse dirancang untuk **jaringan lokal / privat** dan harus
dioperasikan seperti itu:

- **Server tanpa TLS.** Semua traffic HTTP antara client, server, dan
  dashboard berjalan tanpa enkripsi di LAN. Jangan expose server ke
  internet. Bila akses dari luar LAN dibutuhkan, letakkan server di
  belakang VPN / reverse proxy TLS yang dikelola sendiri — itu di luar
  cakupan proyek ini.
- **Token client** hanya disimpan sebagai hash SHA-256 di server dan
  terproteksi DPAPI (machine-scope) di PC client. Token bisa dirotasi
  dan dicabut dari dashboard tanpa restart.
- **Kata sandi admin** disimpan sebagai hash PBKDF2 ber-salt di
  database. Server menolak start tanpa
  `WORKPULSE_ADMIN_PASSWORD_HASH` (fail-closed).
- **MSI dan binari v1.0.0 belum ditandatangani** (code signing).
  Periksa SHA-256 MSI dengan file `.sha256` dari Release sebelum
  instalasi.
- **Tidak ada screenshot.** WorkPulse hanya mencatat nama aplikasi
  foreground dan judul jendela/dokumen sebagai interval; isi ketikan
  dan percakapan tidak pernah direkam. Daftar pengecualian (mis.
  perbankan, kesehatan, pesan pribadi) membuat aplikasi/situs
  tertentu tidak dicatat sama sekali.
