# WorkPulse Server

Server penerima data WorkPulse: client (PC kantor) mendorong baris
JSONL hasil pencatatan ke server ini lewat HTTP, server menyimpan per
client dan menyediakan endpoint baca untuk dashboard.

Satu-satunya sumber kebenaran adalah berkas JSONL per client
(`<data_root>/<client_id>/activity_YYYY-MM-DD.jsonl`). SQLite hanya
read-model yang bisa dibangun ulang penuh dari JSONL saat startup.

Dashboard web disajikan langsung oleh server di `/` — file statis di
`src/WorkPulse.Server/wwwroot/`. Panduan instalasi server ada di
[Tutorial: instalasi server](../docs/tutorials/install-server.md); daftar
lengkap variabel konfigurasi ada di
[Referensi: konfigurasi](../docs/reference/konfigurasi.md).

## Menjalankan lokal (pengembangan)

```bash
cd server
dotnet run --project src/WorkPulse.Server/WorkPulse.Server.csproj --urls http://localhost:5199
```

Server jalan di port 5199. Data disimpan di `./data/` kecuali diatur
lewat variabel lingkungan. Prasyarat: .NET SDK 10 — versi dipin lewat
`global.json`.

## Konfigurasi (variabel lingkungan)

| Variabel | Default | Keterangan |
|---|---|---|
| `WORKPULSE_DATA_ROOT` | `./data` | Folder data (JSONL + SQLite per client) |
| `WORKPULSE_TOKENS_FILE` | `<data>/tokens.json` | Peta client_id → hash token SHA-256 |
| `WORKPULSE_DISCOVERY_PORT` | `5198` | Port UDP listener discovery LAN |
| `WORKPULSE_DISCOVERY_ENABLED` | `true` | Listener discovery aktif |
| `WORKPULSE_ADMIN_PASSWORD_HASH` | — (wajib) | SHA-256 hex (64 karakter) kata sandi admin; tanpa ini server menolak start |
| `ADMIN_INITIAL_PASSWORD` | kata sandi awal default (lihat `DefaultInitialPassword` di kode) | Kata sandi awal akun Admin utama saat instalasi pertama |
| `ADMIN_RESET_PASSWORD` | — | Hanya saat reset: kata sandi baru Admin utama; isi lalu restart container, hapus sesudah reset berhasil |
| `WORKPULSE_RETENTION_DAYS` | `90` | Retensi data otomatis (hari) |
| `WORKPULSE_RETENTION_ENABLED` | `true` | Sweep retensi aktif |
| `WORKPULSE_COOKIE_SECURE` | `false` | Cookie sesi Secure; hanya `true` bila sudah ada TLS |
| `WORKPULSE_IMAGE_VERSION` | `dev` | Versi image yang sedang jalan (diisi otomatis oleh workflow Docker dari tag rilis; dipakai Check-for-updates) |
| `ASPNETCORE_URLS` | — | Alamat listen, mis. `http://+:5199` |

## Enrollment client baru

Setiap client punya `client_id` (GUID, dibuat sekali saat pairing dan
disimpan di PC client) dan token rahasia. Server hanya menyimpan hash
SHA-256 dari token, bukan tokennya.

Cara utama adalah **kode pairing 6 digit** dari dashboard (Pengaturan
→ Pairing): admin menerbitkan sesi pairing 5 menit untuk satu nama PC,
lalu di PC client dijalankan sebagai administrator:

```
WorkPulseService.exe enroll --server-url http://<IP-server>:5199 --pc-name <nama-PC> --code <6 digit>
```

Perintah ini menukar kode dengan token panjang (disimpan terproteksi
DPAPI di PC), mengaktifkan uploader, dan mendaftarkan PC ke server.
Sesudah itu restart Service. PC yang di-install ulang mendapat
`client_id` baru — histori lama tidak ikut pindah.

## Endpoint

| Endpoint | Keterangan |
|---|---|
| `GET /health` | Health check → `{"status":"ok"}` |
| `POST /ingest/{client_id}/activity/{date}` | Terima batch JSONL (Bearer client) |
| `GET /clients/{client_id}/config` | Interval live + daftar pengecualian (Bearer client) |
| `GET /clients` | Daftar client + `last_seen` |
| `GET /clients/discovered` | Client terdeteksi lewat discovery LAN + `enrolled` |
| `GET /clients/{client_id}/latest` | State terbaru hari ini |
| `GET /clients/{client_id}/timeline?date=YYYY-MM-DD` | Timeline satu hari |
| `GET /client/updates/manifest` | Manifest update Agent (Bearer client) |
| `GET /client/updates/package/{version}` | Unduh paket update Agent (Bearer client) |

Endpoint admin lengkap ada di [Referensi: endpoint](../docs/reference/endpoint.md).

## Discovery LAN

Client mengumumkan dirinya lewat UDP broadcast di LAN setiap 60 detik
(port 5198), supaya server menemukannya tanpa enrollment dulu. Server
mencatat setiap pengumuman di tabel `discovered_clients`
(`client_id`, `hostname`, `lan_ip`, `version`, `first_seen`,
`last_seen`).

**Discovery = siapa yang ADA. Token = siapa yang BOLEH upload.**
Client yang terdeteksi tapi belum di-enroll terlihat di daftar ini,
tapi upload-nya tetap ditolak (401) sampai di-enroll sekali. Server
tidak pernah menerbitkan token otomatis saat pertama melihat client.

Format datagram (JSON, maks 2048 byte):

```json
{"protocol_version":1,"client_id":"11111111-2222-3333-4444-555555555555","hostname":"PC-01","version":"1.0.0.0","uploader_enabled":false}
```

**Docker: container HARUS memakai `network_mode: host`** untuk
menerima broadcast LAN — network bridge Docker tidak meneruskan
broadcast ke container.

## Format ingest

`{date}` format `YYYY-MM-DD`. Header wajib:
`Authorization: Bearer <token>`. Body:

```json
{
  "protocol_version": 1,
  "lines": [
    {
      "start": "2026-12-23T04:18:25.0000000+07:00",
      "end": "2026-12-23T04:18:36.7030000+07:00",
      "dur": 11,
      "state": "active_app",
      "app": "chrome.exe",
      "title": "Portal Layanan - Google Chrome"
    }
  ]
}
```

`state` dikirim sebagai string snake_case (`boot_login_screen`,
`desktop_idle`, `active_app`, `locked`, `sleep_hibernate`, `shutdown`)
— sama persis seperti di berkas JSONL client. Response:

```json
{ "accepted": 1, "duplicates": 0, "rejected": 0, "excluded": 0, "errors": [] }
```

`excluded` = baris valid yang dibuang karena cocok dengan daftar
pengecualian — tidak ditulis ke JSONL/SQLite.

Dedupe: kombinasi `(client_id, start, end, state, app, title)` unik —
batch yang sama dikirim dua kali akan dihitung `duplicates`, bukan
duplikat data. Batas batch: 500 baris (lebih dari itu → 413).

## Daftar pengecualian

Aplikasi/situs yang tidak dicatat sama sekali. Server membaca daftar
dari `<dataRoot>/exclusions.json` bila ada, bila tidak dari default
bawaan image (`server/exclusions.default.json`, seed: perbankan,
kesehatan, pesan pribadi). File override dibaca ulang otomatis tanpa
restart; yang korup → default + log error WP-PRV-001.

`GET /clients/{client_id}/config` (Bearer client) selalu membawa field
`exclusions` — array aturan `{"kind":"process"|"title","pattern":"..."}` —
yang diambil client tiap ~30 detik. Detail format dan semantik
pencocokan (process = sama persis setelah normalisasi; title = batas
kata) ada di [Penjelasan: keamanan dan privasi](../docs/explanation/keamanan-privasi.md).

## Docker

Image dipublish ke GitHub Container Registry saat tag rilis `v*`:

```
ghcr.io/maynardooo/workpulse-server:1.0.0
```

Image multi-stage (sdk:10.0 → aspnet:10.0), berjalan sebagai user
non-root `workpulse`, expose 5199, volume `/data`. Jangan pakai `-p` /
bridge bila discovery dipakai — container harus memakai
`network_mode: host` (lihat `docker-compose.yml` di root repo).

## Verifikasi (gate)

```bash
dotnet test server/WorkPulse.Server.sln -c Release
dotnet format server/WorkPulse.Server.sln --verify-no-changes
dotnet build server/WorkPulse.Server.sln -c Release /p:RunAnalyzers=true /p:TreatWarningsAsErrors=true
```
