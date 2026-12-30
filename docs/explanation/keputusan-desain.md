---
layout: default
title: Keputusan desain
parent: Penjelasan
nav_order: 4
---

# Keputusan desain

Pilihan penting di WorkPulse beserta alasannya. Bila suatu nilai
dipertanyakan, halaman ini yang dirujuk.

## Ambang dan default

| Keputusan | Nilai | Alasan |
|---|---|---|
| Idle → `desktop_idle` | 3 menit tanpa input | Cukup lama untuk jeda baca/berpikir, cukup pendek untuk menangkap PC yang ditinggal |
| Debounce ganti window | 2 detik | Abaikan Alt+Tab sesaat tanpa kehilangan perpindahan sungguhan |
| Pecah interval terbuka | Tiap 15 menit | Sesi pasif tetap tercatat walau tidak ada transisi |
| Ambang "Banyak tidak aktif" | 2 jam ATAU 30% waktu tercatat per hari | Mana yang tercapai lebih dulu; batas yang bisa dijelaskan ke pegawai |
| Jam kerja skor produktivitas | 08:00–17:00 minus 12:00–13:00 (480 menit) | Jam kerja kantor; meeting dihitung penuh sebagai kerja, media tidak masuk skor |
| Ambang selisih jam | 60 detik | Jam PC yang meleset lebih dari ini dikoreksi otomatis (TimeSync) |
| Retensi data | 90 hari | Cukup untuk laporan triwulanan; data lama dihapus otomatis |
| Sesi pairing | 5 menit, kode ganti tiap 30 detik | Cukup untuk satu enrollment; kode yang bocor cepat kedaluwarsa |
| Sesi admin | Cookie HttpOnly 7 hari | Admin tidak login berulang tiap hari, tapi sesi tidak abadi |
| Rate limit login | 5 gagal per IP per 15 menit | Menahan tebakan kata sandi tanpa mengunci admin yang salah ketik sesekali |

## Pilihan arsitektur

- **JSONL sebagai sumber kebenaran, SQLite sebagai read-model.**
  JSONL append-only tahan mati listrik dan mudah dibaca manusia;
  SQLite dibangun ulang penuh dari JSONL saat startup, jadi
  read-model yang rusak bisa dipulihkan tanpa kehilangan data.
- **Service satu-satunya penulis JSONL.** Agent tidak menulis file
  data langsung — satu penulis menghilangkan race dan korupsi file.
- **Standalone per client.** Sesudah instalasi, client jalan sendiri
  tanpa campur tangan: Service menyala saat boot, Agent dinyalakan
  ulang bila ditutup, uploader mengirim ulang yang tertunda.
- **Server tidak self-update lewat dashboard.** Update server adalah
  `docker compose pull` + `up -d` dari image GHCR — operasi
  infrastruktur yang dilakukan di mesin server, bukan dari browser.
  Dashboard hanya memperbarui Agent.
- **Discovery LAN terpisah dari enrollment.** Discovery menjawab
  "siapa yang ada"; token menjawab "siapa yang boleh upload". Server
  tidak pernah menerbitkan token otomatis saat pertama melihat
  client.
- **Tanpa TLS di v1.0.0.** Server untuk LAN / jaringan privat.
  Menambah TLS adalah pekerjaan tersendiri (reverse proxy / CA
  lokal) dan tidak dicampur ke rilis ini.
- **Satu nomor versi per rilis client** (`X.Y.Z` dari tag `vX.Y.Z`)
  untuk MSI, assembly, dan `agent_version` di dashboard — supaya
  mekanisme update tidak buta.
