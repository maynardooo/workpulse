---
layout: default
title: Instalasi client pertama
parent: Tutorial
nav_order: 2
---

# Instalasi client pertama

Tutorial ini memasang WorkPulse di satu PC Windows (client), dari
unduhan MSI sampai PC muncul di dashboard dan melapor. Lakukan sekali
per PC.

## Yang dibutuhkan

- PC Windows 10/11, dengan akses administrator.
- Server WorkPulse sudah jalan dan bisa dijangkau dari PC ini
  (lihat [Tutorial: instalasi server](install-server.md)).
- Akses admin ke dashboard server (untuk menerbitkan kode pairing).

## Langkah 1 — Unduh MSI

Dari halaman Release repo ini, unduh:

- `WorkPulse-1.0.0-x64.msi`
- `WorkPulse-1.0.0-x64.msi.sha256` (checksum)

Periksa SHA-256 sebelum instalasi (di PowerShell, sebagai
administrator):

```powershell
Get-FileHash .\WorkPulse-1.0.0-x64.msi -Algorithm SHA256
```

Hasilnya harus sama persis dengan isi file `.sha256`. Bila berbeda,
jangan instal — unduh ulang.

## Langkah 2 — Instal MSI

Klik dua kali MSI, atau dari PowerShell sebagai administrator:

```powershell
msiexec /i WorkPulse-1.0.0-x64.msi /quiet /norestart /l*v install.log
```

Yang terpasang:

- `WorkPulseService` — Windows Service (start otomatis, LocalSystem)
  di `C:\Program Files\WorkPulse\`.
- `WorkPulseAgent` — Agent sesi pegawai di
  `C:\Program Files\WorkPulse\Agent\`.
- Service langsung jalan, tapi uploader belum aktif — PC belum
  terdaftar di server sampai langkah enrollment di bawah.

> **Migrasi dari pra-rilis 1.0.44–1.0.48:** uninstall dulu versi
> pra-rilisnya, lalu instal MSI 1.0.0. Windows Installer menolak
> "downgrade" numerik (1.0.0 < 1.0.44), jadi upgrade langsung tidak
> bisa. Identitas PC di `C:\ProgramData\WorkPulse\` tidak ikut
> terhapus saat uninstall.

## Langkah 3 — Terbitkan kode pairing (di dashboard)

1. Buka dashboard server, masuk ke **Pengaturan**.
2. Di panel Pairing, isi **nama PC** (mis. `PC-01`) lalu terbitkan.
3. Dashboard menampilkan **kode 6 digit** untuk nama PC itu.
   - Sesi pairing berlaku **5 menit**; kode diganti tiap 30 detik —
     pakai kode yang tampil saat ini.
   - Satu nama PC hanya boleh dipakai satu PC terdaftar; nama yang
     sudah dipakai PC lain ditolak.

## Langkah 4 — Enrollment (di PC client)

Di PC client, sebagai administrator, jalankan dari folder instalasi:

```powershell
cd 'C:\Program Files\WorkPulse'
.\WorkPulseService.exe enroll --server-url http://<IP-server>:5199 --pc-name <nama-PC> --code <6 digit>
```

Perintah ini menukar kode pairing dengan token panjang (disimpan
terproteksi DPAPI di PC), mengaktifkan uploader, dan mendaftarkan PC
ke server. Sesudah itu restart Service:

```powershell
sc.exe stop WorkPulseService
sc.exe start WorkPulseService
```

## Langkah 5 — Periksa di dashboard

1. Buka dashboard → **PC & Agent**: PC baru muncul dengan nama yang
   didaftarkan.
2. Buka PC itu dan pakai komputer seperti biasa beberapa menit.
3. Kembali ke dashboard: status PC berubah aktif, timeline mulai
   terisi, dan `agent_version` menampilkan `1.0.0`.

PC yang di-install ulang mendapat identitas baru — histori lama tidak
ikut pindah.

## Bila ada masalah

- `sc.exe query WorkPulseService` tidak RUNNING: periksa log Service
  di `C:\ProgramData\WorkPulse\Service\Logs\`.
- PC tidak muncul di dashboard: pastikan URL server benar, port 5199
  bisa dijangkau dari PC (`Test-NetConnection <IP-server> -Port 5199`),
  dan enrollment berhasil (token tersimpan di
  `C:\ProgramData\WorkPulse\Auth\token.dat`).
- Kode pairing ditolak: kode berganti tiap 30 detik — pakai kode yang
  tampil saat ini; bila sesi sudah lewat 5 menit, terbitkan lagi.
  Sesudah 3 percobaan salah dalam satu sesi, atau 5 kode salah dari
  satu IP dalam 15 menit, percobaan ditolak sementara.
