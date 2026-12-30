---
layout: default
title: Cek pembaruan
parent: Panduan
nav_order: 2
---

# Cek pembaruan

Ada dua cek pembaruan yang **terpisah** — jangan dicampur:

- **Cek server** — di **Pengaturan**. Membandingkan versi server yang
  sedang jalan dengan rilis terbaru di GitHub Container Registry.
- **Cek Agent** — di **PC & Agent**. Membandingkan versi Agent yang
  terpasang dengan manifest update di server.

## Cek pembaruan server (Pengaturan)

1. Buka dashboard → **Pengaturan**.
2. Klik **Periksa pembaruan server**.

Server meminta token anonim ke `ghcr.io`, lalu membaca daftar tag
image `workpulse-server` dan mengambil tag stabil tertinggi
(SemVer `X.Y.Z`; `latest` dan prerelease diabaikan). Hasilnya salah
satu dari:

- **Sudah versi terbaru** — versi jalan sama dengan tag tertinggi.
- **Update tersedia: X.Y.Z** — ada tag lebih tinggi. Perbarui server
  dengan `docker compose pull` + `docker compose up -d` di mesin
  server. Dashboard tidak memperbarui server sendiri.
- **Tidak bisa mengecek** — server tidak mencapai `ghcr.io`
  (WP-UPD-009). Periksa koneksi internet server. Pada instalasi
  offline (tarball), tombol menyatakan tidak bisa mengecek — bukan
  menampilkan "sudah terbaru".
- **Versi server tidak diketahui** (WP-UPD-010) — image tidak membawa
  `WORKPULSE_IMAGE_VERSION`. Build ulang image lewat workflow Docker
  (build-arg terisi otomatis dari tag rilis).

Pengecekan hanya terjadi saat tombol diklik — server tidak pernah
fetch internet sendiri di luar klik ini.

## Cek pembaruan Agent (PC & Agent)

1. Buka dashboard → **PC & Agent**.
2. Lihat penanda update di tiap PC: versi Agent yang terpasang
   dibandingkan dengan manifest update di server.

Bila ada Agent baru yang diterbitkan (lihat
[Panduan: update Agent lewat upload](update-agent.md)), client yang
mengecek update akan mengunduh dan memasangnya otomatis. Tidak ada
tombol "cek" manual untuk Agent — penanda di dashboard menunjukkan
keadaan terakhir yang dilaporkan client.
