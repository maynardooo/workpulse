---
layout: default
title: Tambah PC
parent: Panduan
nav_order: 4
---

# Tambah PC

Menambahkan satu PC Windows ke WorkPulse: instal MSI, lalu daftarkan
lewat kode pairing. Langkah lengkap ada di
[Tutorial: instalasi client pertama](../tutorials/install-client.md);
halaman ini merangkum tugasnya saja.

## Ringkas

1. Instal MSI di PC (sebagai administrator).
2. Di dashboard → **Pengaturan** → panel Pairing: isi nama PC, lalu
   terbitkan — catat **kode 6 digit** yang tampil.
3. Di PC, sebagai administrator:
   `WorkPulseService.exe enroll --server-url http://<IP-server>:5199 --pc-name <nama-PC> --code <6 digit>`
4. Restart Service di PC.
5. Periksa PC muncul di dashboard → **PC & Agent**.

## Yang perlu diingat

- Sesi pairing berlaku **5 menit**; kode diganti tiap 30 detik.
  Pakai kode yang tampil saat ini.
- Nama PC harus unik — nama yang sudah dipakai PC terdaftar ditolak.
- PC yang di-install ulang mendapat identitas baru; histori lama
  tidak ikut pindah.
- PC yang terdeteksi lewat discovery LAN tapi belum di-enroll hanya
  terlihat di daftar — upload-nya tetap ditolak sampai enrollment
  selesai.

## Hapus PC

1. Buka dashboard → **PC & Agent** (atau Detail PC).
2. Pilih PC → **Hapus koneksi**. Dashboard meminta konfirmasi nama PC.
3. Penghapusan tercatat di audit log. Token PC itu dicabut — PC yang
   sama harus enrollment ulang bila ingin kembali.

## Rotasi dan pencabutan token

Token client bisa dirotasi dan dicabut dari dashboard tanpa restart
server. Token hanya disimpan sebagai hash SHA-256 di server.
