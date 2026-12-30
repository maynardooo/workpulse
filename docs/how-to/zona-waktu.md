---
layout: default
title: Ubah zona waktu server
parent: Panduan
nav_order: 7
---

# Ubah zona waktu server

## Default: ikut zona host

Container mengikuti zona waktu host lewat mount `/etc/localtime` +
`/etc/timezone` di `docker-compose.yml`. Jangan hardcode zona di
compose (mis. `TZ=...`); host yang menentukan — server kantor memakai
zona lokal mesinnya.

## Override dari dashboard (tanpa restart)

1. Buka dashboard → **Pengaturan** → kartu **Zona waktu server**.
2. Pilih zona waktu, lalu simpan.

Override ini mengalahkan zona host dan berlaku tanpa restart
container. Client mengikuti jam server secara otomatis
([Penjelasan: cara kerja WorkPulse](../explanation/cara-kerja.md)).

## Ambang selisih jam

Server menampilkan selisih jam tiap PC terhadap jam server, dengan
penanda bila melewati ambang (default **60 detik**). Ambang bisa
diubah admin dari dashboard. Client yang selisihnya melewati ambang
menyesuaikan jamnya sendiri secara otomatis (TimeSync) — teruji di PC
Windows nyata.
