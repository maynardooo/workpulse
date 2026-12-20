# Skema JSONL Harian v2 (State-Transition Lifecycle Logging)
## Field tiap baris JSONL

| Field | Tipe | Keterangan |
|---|---|---|
| `start` | string | Waktu mulai periode state, ISO 8601 dengan offset |
| `end` | string | Waktu selesai periode state, ISO 8601 dengan offset |
| `dur` | integer | Durasi detik (end − start). SHUTDOWN = 0. |
| `state` | string | Salah satu dari 6 state siklus hidup (lihat tabel bawah) |
| `app` | string | Nama proses (untuk SLEEP_HIBERNATE dan SHUTDOWN: "SYSTEM") |
| `title` | string | Judul jendela / keterangan (lihat tabel bawah) |

## Enam State Siklus Hidup

| State | Kondisi | app | title |
|---|---|---|---|
| `boot_login_screen` | Service jalan setelah boot, belum ada user login | `SYSTEM` | `Windows Sign-in` |
| `desktop_idle` | Sudah login, tapi tidak ada input ≥ 3 menit | Nama proses foreground | Judul foreground (atau kosong) |
| `active_app` | Berinteraksi dengan aplikasi foreground | Nama proses foreground | Judul foreground (termasuk dokumen Office) |
| `locked` | Layar terkunci (Win+L / otomatis) | `SYSTEM` | `Lock Screen` |
| `sleep_hibernate` | Mode tidur/hibernate | `SYSTEM` | `System Sleep` |
| `shutdown` | Sistem dimatikan/restart | `SYSTEM` | `System Shutdown` |

## Contoh Baris JSONL

```json
{"start":"2026-12-21T08:00:00+07:00","end":"2026-12-21T10:15:00+07:00","dur":8100,"state":"active_app","app":"chrome.exe","title":"Portal Layanan - Google Chrome"}
{"start":"2026-12-21T10:15:00+07:00","end":"2026-12-21T11:15:00+07:00","dur":3600,"state":"locked","app":"SYSTEM","title":"Lock Screen"}
{"start":"2026-12-21T11:15:00+07:00","end":"2026-12-21T13:15:00+07:00","dur":7200,"state":"active_app","app":"WINWORD.EXE","title":"Laporan.docx - Word"}
{"start":"2026-12-21T13:15:00+07:00","end":"2026-12-21T14:15:00+07:00","dur":3600,"state":"sleep_hibernate","app":"SYSTEM","title":"System Sleep"}
{"start":"2026-12-21T14:15:00+07:00","end":"2026-12-21T17:00:00+07:00","dur":10200,"state":"active_app","app":"chrome.exe","title":"Intranet Kantor"}
{"start":"2026-12-21T17:00:00+07:00","end":"2026-12-21T17:00:00+07:00","dur":0,"state":"shutdown","app":"SYSTEM","title":"System Shutdown"}
```

## Keputusan v2

1. JSONL, bukan JSON array. Setiap baris ditulis segera (append + flush
   dengan WriteThrough) untuk ketahanan mati listrik. Tidak ada rollover
   tengah malam — file harian ditulis seiring transisi terjadi.
2. Enam state siklus hidup. Diganti dari 7 state v1 (off, boot,
   active, idle, locked, logged_out, sleep) menjadi 6 state v2
   (boot_login_screen, desktop_idle, active_app, locked,
   sleep_hibernate, shutdown). State logged_out digabung ke
   desktop_idle/shutdown; boot diganti boot_login_screen; off
   tidak lagi dicatat.
3. Nama baru: WorkPulse. Ganti semua penamaan MonitoringKantor →
   WorkPulse: nama service (WorkPulseService), nama pipe
   (WorkPulse.Agent.{SID}), path data
   (C:\\ProgramData\\WorkPulse\\Data\\), dan nama produk.
4. Agen hanya mengirim saat state berubah. Tidak ada polling per detik.
   Debounce 2 detik untuk perubahan window foreground. Idle terdeteksi via
   GetLastInputInfo (3 menit tanpa input → desktop_idle).
5. Service adalah satu-satunya penulis JSONL. Agen hanya mengirim event
   transisi state via named pipe; Service menutup periode lama dan membuka
   periode baru, lalu menulis baris JSONL segera.
6. Data path v2: C:\\ProgramData\\WorkPulse\\Data\\. Tidak bentrok dengan
   instalasi v1 yang masih menggunakan C:\\ProgramData\\MonitoringKantor\\Data\\.

> **STATUS: FINAL — disetujui sebagai JSONL v2.**
>
> Dokumen ini adalah kontrak struktur JSONL harian versi 2. Format berubah dari
> JSON array (`[...]`) menjadi JSONL (satu objek JSON per baris) untuk ketahanan
> mati listrik: setiap baris ditulis segera saat transisi state terjadi, bukan
> ditahan di memori sampai tengah malam.
>
> File contoh: `docs/example-activity-2026-12-21.jsonl`
>
> Aturan yang dipakai versi ini:
>
> - Satu file JSONL per hari, per PC, dengan nama `activity_YYYY-MM-DD.jsonl`
>   berdasarkan tanggal lokal PC.
> - Setiap baris adalah satu objek JSON yang mewakili periode state yang telah
>   selesai (start → end). Baris ditulis (append) segera saat transisi terjadi.
> - Lokasi data: `C:\ProgramData\WorkPulse\Data\`. Installer membuat folder dan
>   membatasi akses hanya untuk `SYSTEM` dan `Administrators`.
> - Semua waktu memakai ISO 8601 dengan offset zona waktu lokal
>   (contoh: `2026-12-21T08:00:00+07:00`). Semua durasi dalam detik (integer).
> - Timeline tidak ada celah: `end` satu baris = `start` baris berikutnya.
>   Periode berkelanjutan dari boot sampai shutdown.
> - `dur` untuk `SHUTDOWN` adalah `0` (penanda akhir hari).