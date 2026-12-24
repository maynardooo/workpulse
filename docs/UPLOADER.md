# Uploader WorkPulse v2

Uploader mendorong baris JSONL dari PC client ke WorkPulse Server lewat
HTTPS. Hidup di dalam proses Service (thread/task sendiri), tidak pernah
menyentuh jalur pencatatan.

## Arsitektur

```
Service (Session 0, LocalSystem)
  │  JsonLStateWriter → C:\ProgramData\WorkPulse\Data\activity_YYYY-MM-DD.jsonl
  │
  ├─ UploaderWorker (BackgroundService, loop cadence/backoff)
  │    └─ WorkPulseUploader.UploadOnceAsync()
  │         ├─ JsonlTailReader: baca baris baru dari offset (FileShare.ReadWrite)
  │         ├─ UploadCursorStore: checkpoint per tanggal (atomik)
  │         ├─ FileTokenStore + DpapiTokenProtector: token machine-scope
  │         └─ HttpClient → POST /ingest/{client_id}/activity/{date}
  │              envelope {"protocol_version":1,"lines":[ ... baris raw JSON ... ]}
  └─ MonitorWorker (pencatatan — tidak disentuh uploader)
```

## Aturan yang dipegang

- **Hanya baca JSONL.** Uploader tidak pernah menulis, memotong, atau
  mengganti nama berkas JSONL atau antrean pipe. Cursor hidup di berkas
  sendiri: `C:\ProgramData\WorkPulse\Upload\upload-cursor.json`.
- **At-least-once + dedupe server.** Checkpoint maju hanya untuk baris yang
  sudah dikonfirmasi (`accepted` / `duplicates` / `rejected`). Kirim ulang
  batch yang sama aman (server mengembalikan `duplicates`).
- **Baris `rejected` = permanen** (semua alasan reject server adalah
  validasi: JSON tidak valid, app/title null, end &lt; start, dur &lt; 0).
  Checkpoint tetap maju melewatinya; index + reason dicatat ke log.
- **Retry hanya untuk 5xx / timeout / error jaringan** (exponential backoff
  + jitter, plafon `MaxBackoffSeconds`). 4xx lain (termasuk 400 protocol
  version) = kemungkinan bug/kontrak tidak cocok: catat, backoff, jangan
  retry buta. 401 = token bermasalah: jangan majukan checkpoint, jangan
  retry dengan token yang sama.
- **Baris diteruskan apa adanya** (raw JSON), supaya field baru di masa
  depan (mis. `tag`) tidak terbuang.
- **Cursor per tanggal.** Interval yang dimulai kemarin dan ditutup hari ini
  ditulis Service ke berkas kemarin — jadi checkpoint menyimpan offset
  untuk tiap tanggal, bukan satu offset global.
- **Baris belum selesai ditulis** (tanpa `\n` di akhir berkas) ditahan
  sampai siklus berikutnya. Fragmen akhir yang tidak berubah &gt; 5 menit
  dianggap tulisan robek (crash) dan dilewati dengan Warning.
- **Token tidak pernah masuk log.** Hanya status (401, 5xx, dst).
- **Uploader tidak jalan secara default** (`Uploader:Enabled=false`).
  Service tetap merekam lokal tanpa server sampai admin enroll.

## Konfigurasi (`appsettings.json`, section `Uploader`)

| Kunci | Default | Arti |
|---|---|---|
| `Enabled` | `false` | Aktifkan uploader. |
| `ServerBaseUrl` | `""` | Base URL server, mis. `http://192.168.1.10:8080`. Tanpa trailing slash. |
| `ClientId` | `""` | GUID client (dibuat admin saat enrollment). |
| `TokenFile` | `C:\ProgramData\WorkPulse\Auth\token.dat` | Berkas token terproteksi DPAPI. |
| `CursorFile` | `C:\ProgramData\WorkPulse\Upload\upload-cursor.json` | Berkas checkpoint. |
| `CadenceSeconds` | `90` | Jeda antar siklus (10–3600). |
| `MaxBatchSize` | `500` | Baris per batch (server menolak &gt; 500). |
| `MaxBackoffSeconds` | `600` | Plafon backoff (10–3600). |

## Enrollment (admin, sekali saat instalasi)

Jalankan sebagai administrator di PC client:

```
WorkPulseService.exe enroll --server-url http://192.168.1.10:8080 --client-id <guid> --token <token>
```

Ini menulis token terproteksi DPAPI machine-scope ke
`C:\ProgramData\WorkPulse\Auth\token.dat` dan mengaktifkan uploader di
`appsettings.json` (`Enabled=true`, `ServerBaseUrl`, `ClientId`).
Restart Service sesudahnya. Enrollment butuh Windows (DPAPI).

## Liveness

`last_seen` server hanya naik saat ada baris **baru** yang diterima
(`accepted > 0`). PC yang `locked` semalaman tanpa transisi tidak
menggerakkan `last_seen` — itu keterbatasan yang diketahui, bukan tanda
uploader mati. Mengubah definisi `last_seen` adalah perubahan kontrak
server (keputusan terbuka).

## Tes

`tests/WorkPulse.Service.Tests/UploaderTests.cs` — semua dengan fake
(HTTP handler, token store, protector) + temp dir, jalan di Linux:

- tail reader (baris lengkap vs fragmen, reset, kunci dedupe)
- cursor store (round-trip, korup → null)
- uploader: happy path, duplicates, rejected, forward verbatim,
  baris korup, 500/timeout/401/400, response tidak cocok, catch-up
  2 hari, fragmen robek, validasi cursor, disabled, token hilang
- enrollment (tulis token + update appsettings, URL tidak valid)
- end-to-end melawan server asli — **tidak berjalan** kecuali
  `WORKPULSE_UPLOADER_E2E=1` (server di 127.0.0.1:5199 atau
  `WORKPULSE_UPLOADER_E2E_URL`, client `e2e-client-1`,
  token `e2e-token-123`); tanpa env var test ini return tanpa assert
  (xUnit 2.9 tidak menyediakan skip dinamis)

## Yang masih terbuka

- TLS di LAN: HTTPS (self-signed / CA lokal) vs HTTP biasa.
- Rotasi/pencabutan token (belum didesain).
- ACL folder `C:\ProgramData\WorkPulse\` (temuan N14), termasuk `Auth\`.
- Definisi `last_seen` (lihat Liveness di atas).
- Retention sweep 90 hari (komponen terpisah, bukan uploader).
