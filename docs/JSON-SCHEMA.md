# Skema JSON Harian v1 (Tugas 1)

> **STATUS: FINAL — disetujui sebagai JSON v1.**
>
> Dokumen ini adalah kontrak struktur JSON harian versi 1.
> File contoh: `docs/example-2026-12-18.json` (data fiktif satu hari kerja,
> semua total sudah konsisten dengan periodenya).
>
> Aturan yang dipakai versi ini:
>
> - Satu file JSON per hari, per PC, dengan nama `YYYY-MM-DD.json` berdasarkan
>   tanggal lokal PC.
> - Lokasi data: `C:\ProgramData\MonitoringKantor\Data\`. Installer membuat
>   folder dan membatasi akses hanya untuk `SYSTEM` dan `Administrators`.
> - Semua waktu memakai **ISO 8601 dengan offset zona waktu lokal**
>   (contoh: `2026-12-18T08:05:00+07:00`). Semua durasi dalam **detik (integer)**.
> - Pergantian hari dipotong tepat tengah malam: periode terakhir hari itu berakhir
>   `YYYY-MM-DDT24:00:00` (ditulis sebagai `YYYY-MM-(DD+1)T00:00:00`).
> - `state_periods` adalah garis waktu yang **tidak tumpang tindih**, berurutan
>   tanpa celah, dan menutupi penuh 24 jam (86400 detik). `activity_periods`
>   adalah detail foreground di dalam periode `active` (jumlahnya harus sama
>   dengan `active_seconds` bila dijumlahkan per jendela aktif).
> - Waktu rapat (`meeting_seconds`) **termasuk** di dalam `active_seconds` dan
>   di dalam total aplikasi/browser yang bersangkutan — rapat adalah irisan,
>   bukan kategori terpisah.
> - `privacy_mode: true` berarti hanya nama aplikasi yang dicatat — field
>   `window_title`, `url`, `title`, `document`, dan `meeting_url` wajib
>   dihilangkan. `totals_by_url` dan `totals_by_document` wajib berupa array kosong.
> - Perubahan jam komputer tidak boleh merusak catatan (Tugas 7): Service wajib
>   memakai `monotonic_ms` / urutan event secara internal sebagai pengaman.
>   Nilai internal tersebut bukan bagian dari output JSON v1.
> - v1 mengasumsikan satu pengguna interaktif utama per PC per hari; pergantian
>   beberapa pengguna dalam hari yang sama belum didukung oleh struktur agregat ini.

## Field tingkat atas

| Field | Tipe | Keterangan |
|---|---|---|
| `schema_version` | string | `"1.0"` |
| `date` | string | Tanggal file, `YYYY-MM-DD` |
| `generated_at` | string | ISO 8601 saat file selesai ditulis |
| `machine` | string | Nama PC (hostname) |
| `user` | string | Username Windows pengguna interaktif utama hari itu |
| `privacy_mode` | boolean | `true` = hanya nama aplikasi, tanpa judul/URL/nama dokumen |
| `idle_threshold_minutes` | integer | Ambang idle (default 15, bisa diubah) |
| `boot_time` | string \| null | ISO 8601 waktu komputer hidup (null bila tidak diketahui, mis. Fast Startup) |
| `summary` | object | Ringkasan harian (lihat bawah) |
| `session_events` | array | Event sesi Windows (login/logout/lock/unlock) |
| `state_periods` | array | Garis waktu kondisi komputer (tidak tumpang tindih, total 86400 detik) |
| `activity_periods` | array | Detail foreground: aplikasi / tab browser / dokumen / rapat |

## `summary`

| Field | Tipe | Keterangan |
|---|---|---|
| `active_seconds` | integer | Total waktu dipakai (aktif, termasuk rapat) |
| `idle_seconds` | integer | Total idle (tanpa input ≥ ambang DAN tanpa sinyal rapat) |
| `locked_seconds` | integer | Total layar terkunci |
| `logged_out_seconds` | integer | Total periode logout (belum mati/shutdown) |
| `off_seconds` | integer | Total komputer mati |
| `sleep_seconds` | integer | Total tidur (sleep/hibernate) |
| `boot_seconds` | integer | Total periode boot |
| `meeting_seconds` | integer | Total rapat (Zoom + Meet; irisan dari active) |
| `totals_by_app` | array | `[{ "app": "WINWORD.EXE", "seconds": 4500 }]` |
| `totals_by_url` | array | `[{ "url": "https://...", "browser": "chrome", "seconds": 2400 }]` |
| `totals_by_document` | array | `[{ "document": "Laporan Bulanan.docx", "application": "Microsoft Word", "seconds": 4500 }]` |

## `session_events[]`

| Field | Tipe | Keterangan |
|---|---|---|
| `event` | string | `login` \| `logout` \| `lock` \| `unlock` |
| `time` | string | ISO 8601 |
| `user` | string | Username sesi |

## `state_periods[]`

| Field | Tipe | Keterangan |
|---|---|---|
| `type` | string | `off` \| `boot` \| `active` \| `idle` \| `locked` \| `logged_out` \| `sleep` |
| `start` | string | ISO 8601 |
| `end` | string | ISO 8601 |
| `duration_seconds` | integer | `end - start` dalam detik |

Catatan: periode `off` setelah logout/shutdown hanya bisa disimpulkan Service
saat boot berikutnya (selisih antara event terakhir dan boot) — penyebab pasti
mati (listrik mati / restart / shutdown) tidak selalu bisa dibedakan (bagian 6
rencana).

## `activity_periods[]`

| Field | Tipe | Keterangan |
|---|---|---|
| `type` | string | `app` \| `browser_tab` \| `document` \| `meeting` |
| `start` / `end` | string | ISO 8601 |
| `duration_seconds` | integer | `end - start` dalam detik |
| `app` | string | Nama proses (mis. `WINWORD.EXE`, `chrome.exe`) — semua tipe |
| `window_title` | string | Judul jendela (tipe `app`) |
| `browser` | string | `chrome` \| `edge` \| `firefox` (tipe `browser_tab` / `meeting` Meet) |
| `url` | string | URL lengkap tab aktif (tipe `browser_tab` / `meeting` Meet) |
| `title` | string | Judul tab (tipe `browser_tab`) |
| `application` | string | `Microsoft Word` / `Microsoft Excel` / `Microsoft PowerPoint` (tipe `document`) |
| `document` | string | Nama dokumen yang dibuka (tipe `document`) |
| `meeting_source` | string | `zoom-mic-camera` \| `meet-streaming` \| `capability-access-manager` (tipe `meeting`) |
| `meeting_url` | string | URL Meet bila rapat via Google Meet (tipe `meeting`) |

## Keputusan v1

1. **Username dicatat.** Field `user` menyimpan username Windows pengguna interaktif
   utama; nama PC saja tidak cukup untuk mengaitkan aktivitas dengan pegawai.
2. **`boot` tetap state tersendiri.** Boot bukan aktivitas pegawai dan tidak boleh
   menambah `active_seconds`. `boot_seconds` bernilai `0` bila tidak ada boot.
3. **Nama file `YYYY-MM-DD.json`.** Folder data sudah khusus untuk satu PC sehingga
   prefiks tambahan tidak diperlukan.
4. **Lokasi `C:\ProgramData\MonitoringKantor\Data\`.** Installer (Tugas 8) membuat
   folder dan ACL yang hanya memberi akses kepada `SYSTEM` dan `Administrators`.

