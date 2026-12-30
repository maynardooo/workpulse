---
layout: default
title: Kelola akun admin
parent: Panduan
nav_order: 3
---

# Kelola akun admin

Semua pengelolaan akun admin ada di dashboard → **Pengaturan** →
kartu **Akun Admin**.

## Aturan peran

- Ada satu **Admin utama**, ditampilkan paling atas di kartu Akun Admin.
- Akun `admin` dari instalasi baru adalah Admin utama.
- **Hanya Admin utama** yang boleh:
  - Menunjuk Admin utama yang baru ("Jadikan admin utama") — wajib
    konfirmasi dengan kata sandi Admin utama sendiri.
  - Mereset kata sandi akun lain.
  - Menghapus akun admin.
- Admin biasa **tidak bisa** mempromosikan diri sendiri atau orang
  lain — server menolak permintaan itu.
- **Menghapus akun admin terakhir tidak bisa** — server menolaknya.
- Setiap akun admin bisa diganti namanya; admin mana pun boleh
  mengganti nama akun mana pun.
- Akun yang sedang login ditandai **"Anda"**.

## Ganti kata sandi sendiri

1. Buka Pengaturan → Akun Admin.
2. Pilih akun sendiri → **Ganti kata sandi**.
3. Isi kata sandi lama dan kata sandi baru, lalu simpan.

## Buat akun admin baru

1. Buka Pengaturan → Akun Admin → **Tambah akun**.
2. Isi nama pengguna dan kata sandi awal.
3. Akun baru adalah admin biasa — bukan Admin utama.

## Reset kata sandi akun lain (Admin utama saja)

1. Buka Pengaturan → Akun Admin.
2. Pilih akun yang akan direset → **Reset kata sandi**.
3. Isi kata sandi baru. Akun itu harus mengganti kata sandinya
   sendiri sesudah login berikutnya bila kebijakan itu aktif.

## Reset kata sandi Admin utama yang lupa

Bila kata sandi Admin utama lupa dan tidak ada admin lain yang bisa
mereset:

1. Di file `.env` server, isi:
   `ADMIN_RESET_PASSWORD=<kata sandi baru>`
2. Restart container: `docker compose restart` (atau `up -d`).
3. Login dengan kata sandi baru itu.
4. **Hapus baris `ADMIN_RESET_PASSWORD` dari `.env`** sesudah reset
   berhasil — jangan biarkan kata sandi tertulis di file.

Sesudah kata sandi diganti, kata sandi lama hanya tersimpan sebagai
hash di database dan tidak bisa dipulihkan — hanya bisa direset
dengan cara di atas.
