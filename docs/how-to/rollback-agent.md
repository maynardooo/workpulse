---
layout: default
title: Rollback update Agent
parent: Panduan
nav_order: 6
---

# Rollback update Agent

Ada tiga hal yang berbeda — jangan dicampur:

- **Rollback otomatis updater (bekerja):** bila Agent baru gagal
  start atau gagal heartbeat dalam 60 detik, client kembali sendiri
  ke Agent lama dari backup di PC itu (WP-UPD-006). Ini terjadi
  tanpa campur tangan admin.
- **Rollback lewat server/manifest (belum bisa menurunkan versi):**
  endpoint rollback (`POST /admin/updates/rollback`) menulis ulang
  manifest aktif ke versi lama yang paketnya masih tersimpan di
  server. Tetapi itu **tidak memasang versi lama ke PC yang sudah
  di versi lebih baru**: server hanya menawarkan update bila versi
  manifest lebih baru dari versi Agent yang tercatat untuk PC itu,
  dan client sendiri menolak paket yang versinya tidak lebih baru
  dari yang terpasang. Jadi jangan andalkan rollback manifest untuk
  menarik kembali Agent bermasalah dari PC yang sudah ter-update —
  PC itu akan tetap di versi barunya.
- **Rollback manual per PC (darurat, bekerja):** kembalikan file
  Agent di tiap PC secara manual, seperti di bawah.

## Bila Agent baru bermasalah

Pilih salah satu, sesuai keadaan:

1. **Terbitkan paket perbaikan dengan versi lebih tinggi** lewat
   update biasa ([Panduan: update Agent lewat upload](update-agent.md)).
   Ini jalan yang dianjurkan: PC menerima versi yang lebih baru,
   jadi mekanisme update yang ada memang mengantarnya.
2. **Rollback manual per PC** (di bawah) bila paket perbaikan belum
   ada atau Agent baru merusak client sehingga update biasa tidak
   sampai.

Rollback manifest hanya berguna untuk PC yang masih di versi
**lebih lama** dari versi tujuan — bagi PC itu ia terbaca sebagai
update biasa ke depan, bukan penurunan versi.

## Rollback manual seluruh client (darurat)

Kembalikan tiap PC secara manual (mis. Agent baru merusak
client dan paket perbaikan versi lebih tinggi belum ada):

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
