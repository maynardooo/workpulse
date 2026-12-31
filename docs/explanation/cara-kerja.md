---
layout: default
title: Cara kerja WorkPulse
parent: Penjelasan
nav_order: 1
---

# Cara kerja WorkPulse

Tiga komponen, satu alur data: **Agent → Service → Server →
dashboard.**

```
PC Windows (satu PC = satu client)
  WorkPulseAgent (sesi pegawai)
    → Named Pipe WorkPulse.Agent.{SID}
  WorkPulseService (Session 0, SYSTEM)
    → tulis JSONL harian (append + WriteThrough)
    → unggah JSONL ke server (HTTP, batch ≤ 500 baris)
    → kirim live state tiap 2 detik

Server Linux (Docker, satu container)
  ASP.NET Core: API + dashboard
    → simpan JSONL per client (<data>/<client_id>/activity_YYYY-MM-DD.jsonl)
    → bangun SQLite read-model dari JSONL saat startup
    → sajikan dashboard web di /
```

## Agent (sesi pegawai)

Agent berjalan di sesi pengguna dan mengamati:

- Aplikasi foreground dan judul jendelanya (termasuk nama dokumen
  Word/Excel/PowerPoint).
- Idle — tidak ada input keyboard/mouse selama 3 menit.
- Sinyal meeting — bila aktif, state selalu `active_app`.

Agent hanya mengirim saat state berubah (tidak ada polling per
detik). Perubahan window foreground di-debounce 2 detik (abaikan
Alt+Tab sesaat). Pesan dikirim lewat Named Pipe ke Service dengan
framing length-prefix dan monotonic sequence per sesi.

## Service (Session 0)

Service berjalan sebagai SYSTEM dan:

- Mencatat event login/logout/lock/unlock dari Windows.
- Menyalakan Agent di sesi pegawai — dan menyalakannya lagi bila
  ditutup paksa (watchdog + hard fallback, tanpa batas percobaan yang
  menyerah diam-diam).
- Satu-satunya penulis file JSONL. Setiap transisi state menutup
  periode lama, membuka periode baru, dan menulis satu baris JSONL
  segera (append + flush WriteThrough — tahan mati listrik).
- Mengunggah baris JSONL ke server (at-least-once + dedupe server;
  checkpoint maju hanya untuk baris yang sudah dikonfirmasi).
- Mengirim live state ke server tiap 2 detik.
- Membandingkan jam lokal dengan jam server dan menyesuaikannya
  otomatis bila selisih melewati ambang (TimeSync, default 60 detik).

Pipe memakai ACL ketat: `LocalSystem` + `Administrators` FullControl,
user SID `ReadWrite | Synchronize`. Tidak ada `Everyone`. Service
memvalidasi semua pesan dan menolak input yang tidak dikenali.

## Server (Linux, Docker)

Satu container ASP.NET Core berisi API dan dashboard:

- **Ingest:** menerima batch JSONL per client (Bearer token),
  memvalidasi baris, menulis ke JSONL server, dan memperbarui
  read-model SQLite. Batch yang sama dikirim dua kali dihitung
  `duplicates`, bukan duplikat data.
- **JSONL adalah sumber kebenaran.** SQLite hanya read-model yang
  dibangun ulang penuh dari JSONL saat startup — tahan terhadap baris
  data yang rusak.
- **Discovery LAN:** client mengumumkan diri lewat UDP broadcast
  tiap 60 detik (port 5198); server mencatatnya di
  `discovered_clients`. Discovery hanya menjawab "siapa yang ada" —
  token yang menentukan "siapa yang boleh upload". Server tidak
  pernah menerbitkan token otomatis.
- **Dashboard:** disajikan langsung dari server (`/`), polling
  2 detik: Dashboard live, Laporan, PC & Agent, Pengaturan, dan
  halaman login.
- **Retensi:** background service harian menghapus data lebih lama
  dari 90 hari dari JSONL dan SQLite.
- **Backup:** skrip `server/scripts/backup-server.sh` menyalin data +
  token dengan verifikasi integritas SQLite.

## Tanpa apa

- **Tanpa screenshot.** Hanya nama proses dan judul jendela/dokumen
  yang dicatat sebagai interval.
- **Tanpa driver kernel.** Tidak ada perekaman isi ketikan atau
  percakapan.
- **Tanpa ekstensi browser.** Ekstensi tidak dipakai dan kodenya
  dihapus dari repo.
- **Tanpa TLS di server.** Hanya untuk LAN / jaringan privat.
