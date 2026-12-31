---
layout: default
title: Update Agent lewat upload
parent: Panduan
nav_order: 1
---

# Update Agent lewat upload

Cara memperbarui Agent di semua PC dari dashboard, tanpa instalasi
manual per PC. Yang diperbarui hanya **Agent** — server diperbarui
dengan `docker compose pull`, bukan dari dashboard.

## Alur

1. **Unggah** paket Agent (file zip) + versi + SHA-256.
2. **Verifikasi** — server menghitung ulang SHA-256 file yang
   diunggah.
3. **Update Now** — paket diterbitkan; client mengunduh dan memasang
   Agent baru otomatis.

Tombol **Verifikasi** menyala sesudah unggah berhasil. Tombol
**Update Now** baru menyala sesudah verifikasi berhasil. Bila
verifikasi gagal, Update Now tetap mati.

## Langkah 1 — Siapkan paket

Paket update adalah file zip berisi hasil publish Agent
(`WorkPulseAgent.exe` + runtime), beserta SHA-256-nya. Untuk rilis
resmi, zip dan checksum-nya dibuat dari source tag rilis (lihat
[Referensi: checklist rilis](../reference/release-checklist.md)).

Yang dibutuhkan:

- File zip paket Agent (maksimal 100 MB).
- **Versi** paket, format SemVer `X.Y.Z` (mis. `1.0.1`).
- **SHA-256** paket (64 karakter hex) — dari file checksum yang
  menyertai paket.
- Opsional: `min_service_version` — versi Service minimum yang boleh
  memasang Agent ini. Bila kosong, dipakai versi Agent itu sendiri.
  Nilai ini tidak boleh lebih tinggi dari versi Agent yang
  ditawarkan.

## Langkah 2 — Unggah (PC & Agent)

1. Buka dashboard → **PC & Agent**.
2. Pilih file zip paket Agent.
3. Isi versi dan SHA-256 (dan `min_service_version` bila perlu).
4. Klik **Unggah**.

Unggah menyimpan paket sebagai *staged* (belum aktif). Hash dihitung
saat file diterima; hasilnya tampil di layar (cocok atau tidak).
Bila hash tidak cocok dengan yang dimasukkan, unggah tetap tercatat
— penolakan terjadi di langkah Verifikasi.

## Langkah 3 — Verifikasi

Klik **Verifikasi**. Server menghitung ulang SHA-256 file yang
tersimpan di disk dan membandingkannya.

- **Berhasil:** tombol **Update Now** menyala.
- **Gagal:** tampil pesan persis:

  > SHA 256 Gagal, keamanan file diragukan

  Update Now tetap mati. Jangan paksa terbitkan paket yang hash-nya
  tidak cocok — unduh ulang paket dari sumber yang benar, cocokkan
  checksum-nya, lalu unggah ulang.

## Langkah 4 — Update Now

Klik **Update Now**. Server memasang paket dan menulis ulang manifest
secara atomik. Client yang mengecek update akan mengunduh paket baru,
memverifikasi hash-nya, lalu memasang Agent baru. Bila Agent baru
gagal start, client kembali otomatis ke Agent lama.

Paket versi lama tetap tersimpan di server. Itu saja **tidak**
membuat PC yang sudah di versi baru turun ke versi lama — batas
rollback saat ini dijelaskan di
[Panduan: rollback update Agent](rollback-agent.md).

## Bila ada masalah

| Gejala | Arti | Perbaikan |
|---|---|---|
| Unggah ditolak (WP-UPD-011) | Paket tidak valid: versi bukan SemVer, SHA bukan 64 hex, ukuran > 100 MB, atau isi zip tidak valid / ada entri traversal | Perbaiki paket, lalu unggah ulang |
| Verifikasi gagal (WP-UPD-008) | SHA-256 file tidak cocok | "SHA 256 Gagal, keamanan file diragukan" — unduh ulang paket dari sumber yang benar |
| Update Now tidak menyala | Paket belum terverifikasi | Klik Verifikasi dulu; pastikan berhasil |
| Manifest korup (WP-UPD-007) | `manifest.json` tidak bisa dibaca | Perbaiki manifest di server, lalu `POST /admin/updates/reload` |

## Paket wajib bertanda tangan

Paket update Agent wajib ditandatangani ECDSA P-256 oleh pemegang kunci
rilis. Admin tidak bisa membuat paket sendiri: dashboard menolak paket
tanpa tanda tangan valid saat **Verifikasi** ("Tanda tangan paket tidak
valid, keamanan file diragukan", WP-UPD-012), dan Service di PC
memverifikasi lagi terhadap kunci publik terpin sebelum memasang.
`sequence` paket harus selalu naik; paket lama yang diputar ulang ditolak.
Rollback dilakukan dengan paket `kind: rollback` bertanda tangan
ber-`sequence` lebih tinggi, bukan memutar ulang paket lama.
