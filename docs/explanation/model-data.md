---
layout: default
title: Model data interval
parent: Penjelasan
nav_order: 2
---

# Model data interval

Satu file JSONL per hari per PC (`activity_YYYY-MM-DD.jsonl`). Setiap
baris adalah satu periode state yang sudah selesai, `start` →
`end`, tanpa celah: `end` satu baris = `start` baris berikutnya,
dari boot sampai shutdown.

## Enam state

| State | Kondisi | app | title |
|---|---|---|---|
| `boot_login_screen` | Service jalan setelah boot, belum ada user login | `SYSTEM` | `Windows Sign-in` |
| `desktop_idle` | Sudah login, tapi tidak ada input ≥ 3 menit | Nama proses foreground | Judul foreground (atau kosong) |
| `active_app` | Berinteraksi dengan aplikasi foreground | Nama proses foreground | Judul foreground (termasuk dokumen Office) |
| `locked` | Layar terkunci (Win+L / otomatis) | `SYSTEM` | `Lock Screen` |
| `sleep_hibernate` | Mode tidur/hibernate | `SYSTEM` | `System Sleep` |
| `shutdown` | Sistem dimatikan/restart | `SYSTEM` | `System Shutdown` |

Format tiap baris ada di [Referensi: format data](../reference/format-data.md).

## Aturan pencatatan

- **Hanya saat transisi.** Catatan ditulis saat state berubah, bukan
  polling per detik (~50 baris/hari, bukan 28.800).
- **Debounce 2 detik** untuk perubahan window/app foreground.
- **Idle 3 menit** tanpa input → `desktop_idle`; ada input lagi →
  kembali ke `active_app`.
- **Interval terbuka dipecah tiap 15 menit** agar sesi pasif tetap
  tercatat.
- **Potong harian:** interval yang melewati batas hari dipotong pada
  batas hari, supaya laporan harian benar.
- **Tulis segera:** setiap baris di-append + flush (WriteThrough)
  saat transisi terjadi, tahan mati listrik. Tidak ada rollover
  tengah malam; file harian ditulis seiring transisi terjadi.

## Agregat harian (laporan)

- **Skor produktivitas:** `(menit kerja + menit meeting) / 480`.
  Jam kerja 08:00–17:00 dikurangi istirahat 12:00–13:00. Meeting
  dihitung penuh sebagai kerja; media tidak pernah masuk skor. Bila
  tidak ada data, tampil tanda strip panjang, bukan 0%.
- **"Banyak tidak aktif":** satu hari ditandai bila total idle per PC
  per hari melebihi **2 jam ATAU 30% dari waktu tercatat**, mana
  yang tercapai lebih dulu.
- **Kategori aplikasi:** tiap aplikasi dikelompokkan Produktif /
  Tidak produktif; kategori menentukan skor dan laporan.
