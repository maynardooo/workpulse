---
layout: default
title: Backup dan restore server
parent: Panduan
nav_order: 5
---

# Backup dan restore server

## Backup

Skrip `server/scripts/backup-server.sh` menyalin `./data` (JSONL per
client + SQLite read-model + paket update) dan `./tokens/tokens.json`
ke direktori backup bertanda waktu. Skrip ini:

- Aman dijalankan selagi server jalan (SQLite disalin lewat
  `.backup` agar konsisten).
- Memverifikasi salinan SQLite dengan `PRAGMA integrity_check` —
  backup dinyatakan gagal bila tidak lolos.
- Mempertahankan 14 backup terjadwal terbaru; backup manual
  (mis. `backup-manual-*`) tidak pernah dihapus skrip ini.
- Tidak pernah mencetak isi `tokens.json` — hanya nama file dan
  ukuran.

Salin skrip itu ke folder install server (sejajar dengan
`docker-compose.yml`), lalu jalankan:

```bash
# Backup terjadwal (mis. cron harian 03:00):
./scripts/backup-server.sh
# Backup manual sebelum perubahan besar:
./scripts/backup-server.sh backup-manual-1.0.1
```

Prasyarat: `sqlite3` CLI terpasang di host.

## Restore

1. Hentikan server: `docker compose down`.
2. Salin isi direktori backup kembali ke folder install:
   - `backup-<tanggal>/data/` → `./data/`
   - `backup-<tanggal>/tokens/tokens.json` → `./tokens/tokens.json`
3. Periksa integritas salinan SQLite:
   `sqlite3 ./data/workpulse.db "PRAGMA integrity_check;"` — harus
   `ok`.
4. Jalankan server: `docker compose up -d`.
5. Periksa dashboard menampilkan data seperti sebelum backup.

SQLite adalah read-model — bila `workpulse.db` hilang atau rusak,
server membangunnya ulang penuh dari JSONL saat startup. JSONL adalah
sumber kebenaran; jangan hapus JSONL saat restore.

## Retensi otomatis

Data lebih lama dari 90 hari dihapus otomatis dari JSONL dan SQLite
oleh background service harian (default `WORKPULSE_RETENTION_DAYS=90`).
Backup adalah satu-satunya cara menyimpan data lebih lama dari itu —
atur jadwal backup sebelum data melewati masa retensi.
