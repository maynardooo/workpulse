---
layout: default
title: Instalasi server
parent: Tutorial
nav_order: 1
---

# Instalasi server

Tutorial ini memasang server WorkPulse di mesin Linux dengan Docker,
dari nol sampai login pertama berhasil. Waktu yang dibutuhkan sekitar
15 menit, ditambah unduhan image.

## Yang dibutuhkan

- Mesin Linux (fisik atau virtual) di jaringan kantor, dengan Docker
  dan Docker Compose terpasang.
- Mesin ini harus bisa dijangkau semua PC client lewat LAN (port 5199
  TCP untuk HTTP, port 5198 UDP untuk discovery).
- Kata sandi admin yang akan dipakai — siapkan sebelum mulai.

## Langkah 1 — Siapkan folder install

Buat folder install server, mis. `/opt/workpulse-server`, dan masuk ke
dalamnya:

```bash
sudo mkdir -p /opt/workpulse-server
cd /opt/workpulse-server
```

Salin dua file dari repo ini ke folder tersebut:

- `docker-compose.yml`
- `.env.example` → salin menjadi `.env`

## Langkah 2 — Isi `.env` (wajib)

Buka `.env` dan isi nilai yang wajib:

```bash
# Hitung hash SHA-256 dari kata sandi admin (di terminal server):
printf '%s' 'kata-sandi-admin' | sha256sum
```

Salin 64 karakter hex hasilnya ke `.env`:

```
WORKPULSE_ADMIN_PASSWORD_HASH=<64 karakter hex>
```

Tanpa nilai ini **server menolak start** (fail-closed). Nilai opsional
lainnya:

- `ADMIN_INITIAL_PASSWORD` — kata sandi awal akun Admin utama saat
  instalasi pertama. Bila kosong, dipakai kata sandi awal default
  (lihat konstanta `DefaultInitialPassword` di kode server). Kata
  sandi awal ini hanya ditampilkan di halaman login saat login
  pertama, tidak pernah lagi, dan tidak ada di tempat lain.
- `ADMIN_RESET_PASSWORD` — hanya saat reset kata sandi Admin utama
  yang lupa: isi, restart container, lalu **hapus baris itu** sesudah
  reset berhasil.

`.env` berisi rahasia — jangan pernah di-commit atau dibagikan.

## Langkah 3 — Buat folder data dan token

```bash
mkdir -p data tokens
touch tokens/tokens.json
```

Folder `data` menyimpan JSONL per client + SQLite read-model; folder
`tokens` menyimpan hash token enrollment client.

## Langkah 4 — Tarik image dan jalankan

```bash
docker compose pull
docker compose up -d
```

Image bersifat publik di GitHub Container Registry, jadi pull tidak
butuh login:

```
ghcr.io/maynardooo/workpulse-server:1.0.0
```

Sesudah pull pertama, pin image ke digest agar install berikutnya
memakai image yang persis sama: ganti `:1.0.0` dengan
`@sha256:<digest>` (lihat `docker image inspect`).

Periksa container jalan:

```bash
docker compose ps
docker compose logs -f workpulse-server
```

Sebelum `up`, pastikan port 5199 (TCP) dan 5198 (UDP) belum dipakai
di host:

```bash
ss -ltn | grep 5199
ss -uln | grep 5198
```

Keduanya harus kosong.

## Langkah 5 — Login pertama

Buka `http://<IP-server>:5199/` di browser. Halaman menampilkan kotak
**LOGIN PERTAMA**:

- Nama pengguna: `admin`
- Kata sandi: kata sandi awal (dari `ADMIN_INITIAL_PASSWORD`, atau
  default bila tidak di-set — ditampilkan di halaman ini)

Sesudah login, admin **wajib mengganti kata sandi** sebelum bisa
memakai dashboard. Akun `admin` adalah Admin utama.

## Langkah 6 — Periksa zona waktu

Container mengikuti zona waktu host lewat mount `/etc/localtime` +
`/etc/timezone` di `docker-compose.yml`. Periksa jam di dashboard
(Pengaturan → Zona waktu server) cocok dengan jam kantor. Bila tidak,
lihat [Panduan: ubah zona waktu server](../how-to/zona-waktu.md).

## Selesai

Server jalan. Langkah berikutnya:
[Tutorial: instalasi client pertama](install-client.md).

## Bila ada masalah

- Container langsung berhenti: periksa log — penyebab paling umum
  adalah `WORKPULSE_ADMIN_PASSWORD_HASH` kosong atau bukan 64 hex.
  Server menolak start tanpa itu.
- Dashboard tidak bisa dibuka: pastikan firewall host mengizinkan
  port 5199 TCP dari LAN, dan URL memakai IP/hostname yang benar.
- Client tidak muncul di discovery: container harus memakai
  `network_mode: host` (sudah di template). Network bridge Docker
  tidak meneruskan UDP broadcast.
