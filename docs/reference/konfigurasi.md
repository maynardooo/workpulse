---
layout: default
title: Konfigurasi
parent: Referensi
nav_order: 1
---

# Konfigurasi

## Server (variabel lingkungan)

| Variabel | Default | Wajib | Keterangan |
|---|---|---|---|
| `WORKPULSE_ADMIN_PASSWORD_HASH` | — | Ya | SHA-256 hex (64 karakter) kata sandi admin. Tanpa ini server menolak start (fail-closed). |
| `WORKPULSE_DATA_ROOT` | `./data` | Tidak | Folder data (JSONL + SQLite per client). |
| `WORKPULSE_TOKENS_FILE` | `<data>/tokens.json` | Tidak | Peta client_id → hash token SHA-256. |
| `WORKPULSE_DISCOVERY_PORT` | `5198` | Tidak | Port UDP listener discovery LAN. |
| `WORKPULSE_DISCOVERY_ENABLED` | `true` | Tidak | Listener discovery aktif. |
| `ADMIN_INITIAL_PASSWORD` | kata sandi awal default | Tidak | Kata sandi awal akun Admin utama saat instalasi pertama. |
| `ADMIN_RESET_PASSWORD` | — | Tidak | Hanya saat reset: kata sandi baru Admin utama; isi lalu restart container, hapus sesudah reset berhasil. |
| `WORKPULSE_RETENTION_DAYS` | `90` | Tidak | Retensi data otomatis (hari). |
| `WORKPULSE_RETENTION_ENABLED` | `true` | Tidak | Sweep retensi aktif. |
| `WORKPULSE_COOKIE_SECURE` | `false` | Tidak | Cookie sesi Secure; hanya `true` bila sudah ada TLS. |
| `WORKPULSE_IMAGE_VERSION` | `dev` | Tidak | Versi image yang sedang jalan (diisi otomatis oleh workflow Docker dari tag rilis; dipakai Check-for-updates). |
| `ASPNETCORE_URLS` | — | Tidak | Alamat listen, mis. `http://+:5199`. |

Contoh file `.env` lengkap ada di `.env.example` (hanya placeholder —
salin menjadi `.env` dan isi nilainya).

## Server (compose)

Template `docker-compose.yml` di root repo:

- Image: `ghcr.io/maynardooo/workpulse-server:1.0.0` — ganti dengan
  `@sha256:<digest>` sesudah pull pertama agar install berikutnya
  memakai image yang persis sama.
- `network_mode: host` — **wajib** untuk discovery LAN (bridge Docker
  tidak meneruskan UDP broadcast). Dengan host mode, `ports:`
  diabaikan; server mengikat port langsung di host: HTTP 5199 +
  UDP discovery 5198.
- Volume: `./data:/data`, `./tokens:/app/tokens`,
  `/etc/localtime` + `/etc/timezone` (read-only, zona waktu ikut host).
- `restart: unless-stopped`.

## Client (appsettings.json)

Service membaca `appsettings.json` di folder instalasi
(`C:\Program Files\WorkPulse\`). Kunci penting:

| Kunci | Default | Keterangan |
|---|---|---|
| `Uploader:Enabled` | `false` | Aktifkan uploader (diisi saat enrollment). |
| `Uploader:ServerBaseUrl` | `""` | Base URL server, mis. `http://<IP-server>:5199`. Tanpa trailing slash. |
| `Uploader:ClientId` | `""` | GUID client (dibuat saat enrollment). |
| `Uploader:TokenFile` | `C:\ProgramData\WorkPulse\Auth\token.dat` | Berkas token terproteksi DPAPI. |
| `Uploader:CursorFile` | `C:\ProgramData\WorkPulse\Upload\upload-cursor.json` | Berkas checkpoint upload. |
| `Uploader:CadenceSeconds` | `90` | Jeda antar siklus upload (10–3600). |
| `Uploader:MaxBatchSize` | `500` | Baris per batch (server menolak > 500). |
| `Uploader:MaxBackoffSeconds` | `600` | Plafon backoff (10–3600). |
| `Discovery:Enabled` | `true` | Discovery LAN aktif. |
| `Discovery:Port` | `5198` | Port UDP broadcast + listener server. |
| `Discovery:IntervalSeconds` | `60` | Jeda antar pengumuman (10–3600). |
| `Discovery:IdentityFile` | `""` → `C:\ProgramData\WorkPulse\client.json` | Berkas identitas client. |

`appsettings.json` bersifat `Permanent` + `NeverOverwrite` di MSI —
identitas PC bertahan melewati upgrade DAN uninstall. Jangan timpa
seluruh file saat migrasi; terapkan kembali hanya kunci `Uploader`
bila perlu.

## Port

| Port | Protokol | Arah | Keterangan |
|---|---|---|---|
| 5199 | TCP | Client/dashboard → server | HTTP API + dashboard |
| 5198 | UDP | Client → server (broadcast) | Discovery LAN |

Server harus memakai `network_mode: host` supaya broadcast UDP
sampai ke listener discovery.
