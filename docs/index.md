---
layout: default
title: Beranda
nav_order: 1
description: "Dokumentasi WorkPulse — pencatatan aktivitas PC kantor untuk laporan produktivitas."
permalink: /
---

# Dokumentasi WorkPulse

WorkPulse mencatat aktivitas PC pegawai (Windows) sebagai interval —
aplikasi foreground, keadaan sesi, dan dokumen Office — lalu
mengirimkannya ke server Linux (Docker) yang menyimpan, menampilkan,
dan melaporkannya lewat dashboard web.

Tujuannya sederhana: **data menjelaskan apakah komputer dipakai
produktif atau tidak.** Aplikasi dikelompokkan produktif atau tidak
produktif, sehingga laporan menjawab "komputernya dipakai untuk kerja
atau bukan". Data ini adalah bukti untuk penilaian kinerja (SKP) oleh
atasan — bukan skor otomatis dan bukan temuan disiplin.

## Mulai dari sini

- **[Tutorial](tutorials/index.md)** — mulai dari nol sampai server dan
  client pertama jalan. Baca ini dulu bila baru memasang WorkPulse.
- **[Panduan](how-to/index.md)** — tugas spesifik: update Agent lewat
  upload, ganti kata sandi, tambah PC, backup dan restore.
- **[Penjelasan](explanation/index.md)** — cara kerja WorkPulse, model
  data interval, keamanan dan privasi, keputusan desain.
- **[Referensi](reference/index.md)** — konfigurasi, endpoint, format
  manifest, format data, kode error.

## Yang paling penting

- Server hanya untuk **jaringan lokal / privat** — server tanpa TLS,
  jangan expose ke internet.
- Instalasi server butuh `WORKPULSE_ADMIN_PASSWORD_HASH` (SHA-256 hex
  64 karakter). Tanpa ini server menolak start.
- Login pertama memakai akun `admin` dan kata sandi awal, lalu wajib
  ganti kata sandi.
- Update Agent lewat dashboard; update server lewat
  `docker compose pull` + `up -d` — server tidak self-update lewat
  dashboard.
