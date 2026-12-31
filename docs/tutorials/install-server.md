---
layout: default
title: Instalasi server
parent: Tutorial
nav_order: 1
---

# Instalasi server

Tutorial ini memasang server WorkPulse di mesin Linux dengan Docker,
dari nol sampai akun admin dibuat. Waktu yang dibutuhkan sekitar
15 menit, ditambah unduhan image.

## Yang dibutuhkan

- Mesin Linux (fisik atau virtual) di jaringan kantor, dengan Docker
  dan Docker Compose terpasang.
- Mesin ini harus bisa dijangkau semua PC client lewat LAN (port 5199
  TCP untuk HTTP, port 5198 UDP untuk discovery).

## Langkah 1 — Taruh docker-compose.yml di folder

Buat folder install server, mis. `/opt/workpulse-server`, dan salin
`docker-compose.yml` dari repo ini ke folder tersebut:

```bash
sudo mkdir -p /opt/workpulse-server
cd /opt/workpulse-server
```

Tidak ada `.env` yang wajib, tidak ada kata sandi yang harus disiapkan
dulu, tidak ada folder data yang harus dibuat manual — server membuat
semuanya sendiri saat start.

## Langkah 2 — Jalankan server

```bash
docker compose up -d
```

Image bersifat publik di GitHub Container Registry, jadi pull tidak
butuh login:

```
ghcr.io/maynardooo/workpulse-server:1.0.0
```

Tag `:1.0.0` dipakai apa adanya (tanpa pin digest manual).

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

## Langkah 3 — Buat akun admin

Buka `http://<IP-server>:5199/` di browser. Pertama kali dibuka,
halaman menampilkan form **Buat akun admin pertama**: isi
**Username** yang Anda pilih sendiri (3–64 karakter: huruf, angka,
titik, strip, atau garis bawah), **Password** (minimal 8 karakter),
lalu **Ulangi password**, dan simpan. Akun itu menjadi Admin utama
— apa pun username-nya — dan langsung login ke dashboard.

Form setup hanya muncul **sekali saja**: sesudah akun admin dibuat,
kunjungan berikutnya menampilkan form login biasa — isi
**Username** persis seperti saat dibuat (jangan dikosongkan) dan
**Password**-nya. Satu-satunya jalan form setup muncul lagi adalah
database dihapus total (install baru dari nol).

## Langkah berikutnya (opsional) — Periksa zona waktu

Container mengikuti zona waktu host lewat mount `/etc/localtime` di `docker-compose.yml`. Periksa jam di dashboard
(Pengaturan → Zona waktu server) cocok dengan jam kantor. Bila tidak,
lihat [Panduan: ubah zona waktu server](../how-to/zona-waktu.md).

## Selesai

Server jalan. Langkah berikutnya:
[Tutorial: instalasi client pertama](install-client.md).

## Bila ada masalah

- Container langsung berhenti: periksa log dengan
  `docker compose logs workpulse-server`.
- Dashboard tidak bisa dibuka: pastikan firewall host mengizinkan
  port 5199 TCP dari LAN, dan URL memakai IP/hostname yang benar.
- Client tidak muncul di discovery: container harus memakai
  `network_mode: host` (sudah di template). Network bridge Docker
  tidak meneruskan UDP broadcast.

## Lupa kata sandi admin

Satu-satunya yang masih memakai `.env`: buat file `.env` di folder
install berisi `ADMIN_RESET_PASSWORD=<kata sandi baru>`, restart
container, lalu **hapus baris itu** sesudah reset berhasil. Akun
Admin utama direset dan wajib ganti kata sandi saat login berikutnya.
