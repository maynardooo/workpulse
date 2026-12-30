---
layout: default
title: Endpoint
parent: Referensi
nav_order: 2
---

# Endpoint

Base URL server: `http://<IP-server>:5199`.

Semua endpoint `/admin/...` butuh **sesi admin** (cookie). Semua POST
pengubah state butuh header **`X-CSRF-Token`** (diambil dari
`GET /csrf` sesudah login). Tanpa sesi → 401; tanpa CSRF → 403.

Endpoint client memakai **`Authorization: Bearer <token>`**.

## Publik (tanpa sesi admin)

| Endpoint | Keterangan |
|---|---|
| `GET /health` | Health check → `{"status":"ok"}` |
| `GET /login` | Halaman login |
| `GET /login/first-login` | Penanda setup: `{needs_setup}` (publik) |
| `POST /login/setup` | Buat akun admin pertama (hanya bila belum ada akun; bila sudah ada → 409) |
| `POST /login` | Login admin |
| `POST /logout` | Logout admin |
| `GET /csrf` | Token CSRF untuk sesi ini |
| `POST /pairing/verify` | Tukar kode pairing 6 digit dengan token panjang (dipakai `enroll` di client) |

## Client (Bearer token)

| Endpoint | Keterangan |
|---|---|
| `POST /ingest/{client_id}/activity/{date}` | Terima batch JSONL (maks 500 baris) |
| `POST /live/{client_id}` | Live state client (tiap 2 detik) |
| `GET /clients/{client_id}/config` | Interval live + daftar pengecualian |
| `POST /clients/{client_id}/config` | Perbarui config client |
| `POST /config` | Perbarui config (jalur lama) |
| `GET /client/updates/manifest` | Manifest update Agent |
| `GET /client/updates/package/{version}` | Unduh paket update Agent (zip) |

## Baca (sesi admin)

| Endpoint | Keterangan |
|---|---|
| `GET /clients` | Daftar client + `last_seen` |
| `GET /clients/agents` | Daftar Agent per client |
| `GET /clients/{client_id}/agent` | Detail Agent satu client |
| `GET /clients/discovered` | Client terdeteksi lewat discovery LAN + `enrolled` |
| `GET /clients/{client_id}/latest` | State terbaru hari ini |
| `GET /clients/{client_id}/timeline?date=YYYY-MM-DD` | Timeline satu hari |
| `GET /clients/{client_id}/live` | Live state satu client |
| `GET /rules` | Aturan kategori produktivitas |
| `GET /inventory` | Inventaris aplikasi yang tercatat |
| `GET /admin/me` | Identitas sesi admin |
| `GET /admin/audit` | Log audit |
| `GET /admin/settings-meta` | Metadata pengaturan |
| `GET /admin/export.csv` | Unduh laporan CSV |
| `GET /admin/tokens` | Daftar client terdaftar (+ nama PC hasil pairing) |
| `GET /admin/timezone` | Zona waktu server saat ini |

## Admin (sesi + CSRF)

| Endpoint | Keterangan |
|---|---|
| `POST /admin/accounts` | Buat akun admin |
| `POST /admin/account/change-password` | Ganti kata sandi sendiri |
| `POST /admin/accounts/delete` | Hapus akun admin (Admin utama saja; akun terakhir tidak bisa dihapus) |
| `POST /admin/accounts/rename` | Ganti nama akun admin |
| `POST /admin/accounts/reset-password` | Reset kata sandi akun lain (Admin utama saja) |
| `POST /admin/accounts/set-main` | Jadikan Admin utama (Admin utama saja + konfirmasi kata sandi) |
| `POST /admin/record-print` | Catat pencetakan laporan |
| `POST /admin/record-csv` | Catat unduhan CSV |
| `POST /admin/tokens/rotate` | Rotasi token client |
| `POST /admin/tokens/issue` | Terbitkan token client |
| `POST /admin/tokens/revoke` | Cabut token client |
| `POST /admin/tokens/reload` | Baca ulang `tokens.json` dari disk |
| `POST /admin/clients/delete` | Hapus koneksi PC (konfirmasi nama PC) |
| `POST /clients/{client_id}/rename` | Ganti nama PC |
| `POST /rules` | Perbarui aturan kategori |
| `POST /admin/timezone` | Ubah zona waktu server |
| `POST /admin/clock-threshold` | Ubah ambang selisih jam (detik) |

## Pairing (sesi admin, kecuali verify)

| Endpoint | Keterangan |
|---|---|
| `POST /admin/pairing/issue` | Terbitkan sesi pairing 5 menit untuk satu nama PC (201; 409 bila nama sudah punya sesi aktif / sudah terdaftar) |
| `GET /admin/pairing` | Daftar sesi pairing aktif |
| `GET /admin/pairing/{pcName}` | Kode saat ini + hitung mundur |
| `POST /admin/pairing/close` | Batalkan sesi pairing |
| `POST /pairing/verify` | Publik: tukar kode dengan token (rate limit: 3 percobaan per sesi + 5 kode salah per IP per 15 menit) |

## Update Agent (sesi admin + CSRF)

| Endpoint | Keterangan |
|---|---|
| `POST /admin/updates/upload` | Unggah paket Agent (multipart: `file` zip + `version` + `sha256` + `min_service_version` opsional) |
| `POST /admin/updates/verify` | Verifikasi SHA-256 paket staged (`{version}`); gagal → 400 WP-UPD-008 |
| `POST /admin/updates/publish` | Terbitkan paket terverifikasi (`{version}`) |
| `POST /admin/updates/rollback` | Kembalikan manifest ke versi tersimpan (`{version}`) |
| `POST /admin/updates/reload` | Baca ulang `manifest.json` dari disk |
| `GET /admin/updates/staged/{version}` | Status staged satu versi |
| `GET /admin/updates/published` | Versi paket yang pernah diterbitkan |
| `GET /admin/updates/check-server` | Check-for-updates server via GHCR (klik admin saja) |

Detail alur update ada di
[Panduan: update Agent lewat upload](../how-to/update-agent.md) dan
[Panduan: cek pembaruan](../how-to/cek-pembaruan.md).
Format manifest ada di [Referensi: format manifest](format-manifest.md).
