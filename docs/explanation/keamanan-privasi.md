---
layout: default
title: Keamanan dan privasi
parent: Penjelasan
nav_order: 3
---

# Keamanan dan privasi

## Apa yang dicatat

- Nama proses aplikasi foreground (mis. `chrome.exe`,
  `WINWORD.EXE`).
- Judul jendela / nama dokumen Office (mis. `Laporan.docx - Word`).
- Keadaan sesi: login, logout, lock, unlock, sleep, shutdown.
- Waktu mulai dan selesai tiap periode (interval).

## Apa yang TIDAK dicatat

- **Tidak ada screenshot.**
- **Tidak ada isi ketikan** (keylogging) atau isi percakapan.
- **Tidak ada isi dokumen** — hanya nama/judulnya.
- **Tidak ada URL browser** — ekstensi browser tidak dipakai.

## Daftar pengecualian

Aplikasi/situs tertentu **tidak dicatat sama sekali** — ditegakkan di
client dan di server. Daftar default meliputi perbankan, kesehatan,
dan pesan pribadi (`server/exclusions.default.json`).

- Admin bisa mengubah daftar dari dashboard (Pengaturan) tanpa
  restart; file override `<data>/exclusions.json` dibaca ulang
  otomatis.
- Aturan berbentuk `{"kind":"process"|"title","pattern":"..."}`:
  process = sama persis setelah normalisasi; title = batas kata.
- Baris yang cocok dengan pengecualian dibuang sebelum ditulis
  (dihitung `excluded` di respons ingest) — tidak masuk JSONL maupun
  SQLite.
- Bila file override korup, dipakai daftar default + log error
  WP-PRV-001.

## Bagaimana data dilindungi

- **Token client** hanya disimpan sebagai hash SHA-256 di server dan
  terproteksi DPAPI (machine-scope) di PC client. Token bisa dirotasi
  dan dicabut dari dashboard tanpa restart server.
- **Kata sandi admin** disimpan sebagai hash PBKDF2 ber-salt di
  database. Akun admin pertama dibuat lewat form setup di web saat
  instalasi baru (sekali saja); tidak ada lagi kata sandi awal atau
  hash di `.env`. Login legacy lewat hash env hanya untuk install lama
  yang masih mengesetnya — bila tidak diset, jalur itu tidak tersedia.
- **Sesi admin:** cookie HttpOnly 7 hari, rate limit login (5 gagal
  per IP per 15 menit), CSRF di semua POST pengubah state, header
  keamanan, dan anti-cache sesudah logout.
- **Pipe Agent–Service** memakai ACL ketat (LocalSystem +
  Administrators FullControl; user SID ReadWrite). Service memvalidasi
  semua pesan.
- **Log client** tidak memuat judul jendela di log plaintext.
- **Backup** tidak pernah mencetak isi `tokens.json`.
- **Server tanpa TLS** — hanya untuk LAN / jaringan privat; jangan
  expose ke internet.

## Batas penggunaan data

Data menjelaskan apakah komputer dipakai produktif atau tidak — bukti
untuk penilaian kinerja (SKP) oleh atasan. Data bukan skor otomatis
dan bukan temuan disiplin.
