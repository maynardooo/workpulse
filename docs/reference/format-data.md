---
layout: default
title: Format data
parent: Referensi
nav_order: 4
---

# Format data

## JSONL harian (sumber kebenaran)

Satu file JSONL per hari per PC: `activity_YYYY-MM-DD.jsonl`
(berdasarkan tanggal lokal PC), di
`C:\ProgramData\WorkPulse\Data\` (client) dan
`<data>/<client_id>/` (server). Setiap baris adalah satu objek JSON
yang mewakili satu periode state yang sudah selesai.

| Field | Tipe | Keterangan |
|---|---|---|
| `start` | string | Waktu mulai periode state, ISO 8601 dengan offset |
| `end` | string | Waktu selesai periode state, ISO 8601 dengan offset |
| `dur` | integer | Durasi detik (end − start). SHUTDOWN = 0. |
| `state` | string | Salah satu dari 6 state (lihat bawah) |
| `app` | string | Nama proses (untuk SLEEP_HIBERNATE dan SHUTDOWN: "SYSTEM") |
| `title` | string | Judul jendela / keterangan |

### Enam state

| State | Kondisi | app | title |
|---|---|---|---|
| `boot_login_screen` | Service jalan setelah boot, belum ada user login | `SYSTEM` | `Windows Sign-in` |
| `desktop_idle` | Sudah login, tapi tidak ada input ≥ 3 menit | Nama proses foreground | Judul foreground (atau kosong) |
| `active_app` | Berinteraksi dengan aplikasi foreground | Nama proses foreground | Judul foreground (termasuk dokumen Office) |
| `locked` | Layar terkunci (Win+L / otomatis) | `SYSTEM` | `Lock Screen` |
| `sleep_hibernate` | Mode tidur/hibernate | `SYSTEM` | `System Sleep` |
| `shutdown` | Sistem dimatikan/restart | `SYSTEM` | `System Shutdown` |

### Contoh

```json
{"start":"2026-12-21T08:00:00+07:00","end":"2026-12-21T10:15:00+07:00","dur":8100,"state":"active_app","app":"chrome.exe","title":"Portal Layanan - Google Chrome"}
{"start":"2026-12-21T10:15:00+07:00","end":"2026-12-21T11:15:00+07:00","dur":3600,"state":"locked","app":"SYSTEM","title":"Lock Screen"}
{"start":"2026-12-21T11:15:00+07:00","end":"2026-12-21T13:15:00+07:00","dur":7200,"state":"active_app","app":"WINWORD.EXE","title":"Laporan.docx - Word"}
{"start":"2026-12-21T13:15:00+07:00","end":"2026-12-21T14:15:00+07:00","dur":3600,"state":"sleep_hibernate","app":"SYSTEM","title":"System Sleep"}
{"start":"2026-12-21T14:15:00+07:00","end":"2026-12-21T17:00:00+07:00","dur":10200,"state":"active_app","app":"chrome.exe","title":"Intranet Kantor"}
{"start":"2026-12-21T17:00:00+07:00","end":"2026-12-21T17:00:00+07:00","dur":0,"state":"shutdown","app":"SYSTEM","title":"System Shutdown"}
```

### Aturan

- JSONL, bukan JSON array. Setiap baris ditulis segera (append +
  flush dengan WriteThrough) untuk ketahanan mati listrik.
- Semua waktu memakai ISO 8601 dengan offset zona waktu lokal.
  Semua durasi dalam detik (integer).
- Timeline tidak ada celah: `end` satu baris = `start` baris
  berikutnya. Periode berkelanjutan dari boot sampai shutdown.
- `dur` untuk `shutdown` adalah `0` (penanda akhir hari).
- Interval yang melewati batas hari dipotong pada batas hari.

## Format ingest (client → server)

`POST /ingest/{client_id}/activity/{date}` dengan header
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

Response:

```json
{ "accepted": 1, "duplicates": 0, "rejected": 0, "excluded": 0, "errors": [] }
```

- `duplicates`: baris dengan kombinasi
  `(client_id, start, end, state, app, title)` yang sudah ada —
  kirim ulang batch yang sama aman.
- `rejected`: baris tidak valid (JSON rusak, app/title null,
  end < start, dur < 0) — permanen, tidak dicoba lagi.
- `excluded`: baris valid yang dibuang karena cocok daftar
  pengecualian.
- Batas batch: 500 baris (lebih dari itu → 413).

## Discovery LAN (UDP)

Client mengumumkan diri tiap 60 detik (JSON, maks 2048 byte):

```json
{"protocol_version":1,"client_id":"11111111-2222-3333-4444-555555555555","hostname":"PC-01","version":"1.0.0.0","uploader_enabled":false}
```

Aturan validasi: `protocol_version` harus 1; `client_id` harus GUID;
`hostname` 1–64 karakter tanpa karakter kontrol; `version` 1–32
karakter; `uploader_enabled` harus boolean. Field tambahan diabaikan.
Datagram yang tidak valid diabaikan diam-diam.
