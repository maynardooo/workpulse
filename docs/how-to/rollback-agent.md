---
layout: default
title: Rollback update Agent
parent: Panduan
nav_order: 6
---

# Rollback update Agent

Ada dua rollback yang berbeda — jangan dicampur:

- **Rollback otomatis updater:** bila Agent baru gagal start atau
  gagal heartbeat dalam 60 detik, client kembali sendiri ke Agent
  lama dari backup (WP-UPD-006). Ini terjadi tanpa campur tangan
  admin.
- **Rollback manual lewat dashboard:** admin mengembalikan manifest
  ke versi yang paketnya masih tersimpan di server. Ini yang dibahas
  di halaman ini.

## Rollback lewat dashboard

1. Buka dashboard → **PC & Agent**.
2. Pilih versi paket yang masih tersimpan (daftar versi yang pernah
   diterbitkan).
3. Klik **Rollback ke versi ini**.

Server menulis ulang manifest ke versi itu secara atomik. Client yang
mengecek update akan mengunduh paket versi itu dan memasangnya —
sama seperti update biasa, hanya arah versinya mundur.

Rollback hanya bisa ke versi yang paket + manifest-nya masih
tersimpan di server. Paket lama tidak pernah dihapus saat publish
versi baru.

## Rollback manual seluruh client (darurat)

Bila dashboard tidak bisa dipakai untuk rollback (mis. Agent baru
merusak semua client), kembalikan tiap PC secara manual:

1. Catat keadaan berjalan: `sc.exe query WorkPulseService` → RUNNING;
   versi file kedua exe; `agent_version` di dashboard; satu baris
   JSONL terakhir.
2. Cadangkan `C:\Program Files\WorkPulse\` ke
   `C:\ProgramData\WorkPulse\Updates\backup-pre-rollback\`.
3. Hentikan Service: `sc.exe stop WorkPulseService` (tunggu STOPPED).
4. Salin isi artefak publish versi lama ke
   `C:\Program Files\WorkPulse\`, dengan pembagian layout MSI:
   - Root: seluruh isi artefak, **kecuali** `WorkPulseAgent.exe`,
     `WorkPulseAgent.dll`, dan `appsettings.json`.
   - `Agent\`: seluruh isi artefak, **kecuali**
     `WorkPulseService.exe`, `WorkPulseService.dll`, dan
     `appsettings.json`.
   - `appsettings.json` live **jangan ditimpa** — kunci Uploader di
     dalamnya akan hilang dan uploader mati.
   - `WorkPulse.Core.dll` **jangan dikecualikan** dari `Agent\` —
     `deps.json` Agent memerlukannya.
5. Jalankan Service: `sc.exe start WorkPulseService`.
6. Verifikasi: `sc.exe query` → RUNNING; Agent hidup di sesi pengguna;
   hash kedua exe sama persis dengan hash artefak versi lama; interval
   baru masuk (JSONL bertambah); dashboard menampilkan PC melapor
   dengan `agent_version` versi lama.

Artefak publish dibuat dari source tag rilis (lihat
[Referensi: checklist rilis](../reference/release-checklist.md)):
publish Service + Agent self-contained win-x64 dengan stempel versi,
lalu simpan beserta `SHA256SUMS` dan `VERSION` di luar repo. Jangan
commit binari ke git.

## Kembali ke depan

Jangan biarkan PC di versi lama. Kembali ke depan dengan update Agent
lewat dashboard ([Panduan: update Agent lewat upload](update-agent.md))
atau instal ulang MSI versi yang dituju. **Jangan pakai
`msiexec /i` MSI yang sama versinya** — itu masuk maintenance mode
dan tidak mengubah apa pun.

Data tidak pernah disentuh rollback: `C:\ProgramData\WorkPulse\`
(JSONL + token DPAPI + cursor) tetap utuh — ini yang membuat rollback
aman terhadap data.
