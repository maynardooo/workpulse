# Protokol Browser IPC v1 — Desain Milestone 3

> **Status: protokol v1 diimplementasikan; uji browser Windows nyata masih pending.**
> Dokumen ini mendeskripsikan transport ekstensi → native host → Agen. Ini bukan
> skema laporan harian dan tidak mengubah `docs/JSON-SCHEMA.md` v1.

## 1. Tujuan dan Batas

Protokol membawa snapshot URL/judul tab aktif dan metadata status streaming Meet.
Protokol tidak membawa isi halaman, ketikan, percakapan, audio, video, atau path
output. Native host tidak menulis laporan. Named pipe pada dokumen ini hanya
menghubungkan native host dengan Agen dalam sesi pengguna yang sama.

## 2. Topologi dan Identitas

```text
Chrome/Edge/Firefox extension
  ⇅ native messaging (stdin/stdout, koneksi persisten)
MonitorAgent.NativeHost
  ⇅ named pipe per-SID, CurrentUserOnly
MonitorAgent
```

Nama host native messaging adalah `id.monitoring.kantor.agent`. Nama pipe diturunkan
dari SID pengguna, misalnya `MonitoringKantor.Browser.<SID>`, sehingga sesi pengguna
lain tidak memakai endpoint yang sama. `CurrentUserOnly` membatasi akses lintas user;
protokol ini tidak mengklaim dapat melawan proses jahat yang sudah berjalan sebagai
user yang sama.

Manifest Chrome/Edge memakai `allowed_origins`; Firefox memakai
`allowed_extensions`. Manifest produksi harus terpisah sesuai jenis browser, memakai
path executable absolut, dan hanya memuat ID ekstensi resmi. Placeholder tidak boleh
dipakai sebagai konfigurasi produksi. Registrasi Windows dan force-install adalah
Tugas 8; pengembangan memakai ID/path lokal yang diberikan eksplisit.

## 3. Framing Native Messaging dan Pipe

- Satu pesan adalah UTF-8 JSON tanpa delimiter newline.
- Panjang payload ditulis sebagai unsigned 32-bit little-endian, lalu payload.
- Batas penerimaan adalah 1 MiB per pesan pada kedua transport. Nol, payload
  melewati batas, framing parsial, JSON tidak valid, atau field tidak valid harus
  menghasilkan error berkonteks; koneksi yang framing-nya tidak dapat dipulihkan
  ditutup.
- Pembacaan menangani fragmentasi stream dan beberapa pesan dalam satu buffer.
  EOF di tengah frame adalah error, sedangkan EOF bersih di batas frame adalah
  penutupan normal.
- Stdout native host hanya berisi frame. Log tidak boleh menulis ke stdout atau
  menyalin payload URL/title.
- Semua pembacaan/penulisan asynchronous menerima `CancellationToken`. Penutupan
  stdin, pipe, atau shutdown Agen harus menghentikan loop tanpa catch kosong.

## 4. Snapshot

Contoh pesan ekstensi ke Agen:

```json
{
  "protocol_version": 1,
  "type": "browser_snapshot",
  "session_id": "01HF7Y2N6M2B6Y4D2Z7R4M5N8P",
  "sequence": 42,
  "browser": "chrome",
  "sent_at": "2026-12-19T10:15:30.123Z",
  "active_tab": {
    "tab_id": 123,
    "window_id": 456,
    "url": "https://contoh.invalid/dokumen?id=42#bagian-2",
    "title": "Dokumen contoh"
  },
  "meet_tabs": [
    {
      "tab_id": 123,
      "url": "https://meet.google.com/abc-defg-hij",
      "audio_sending": true,
      "video_sending": false,
      "measured_at": "2026-12-19T10:15:29.500Z"
    }
  ]
}
```

`active_tab` boleh `null` jika tidak ada tab yang dapat dibaca. `meet_tabs` hanya
berisi tab yang menurut pengukuran terbaru sedang mengirim audio dan/atau video.
ID tab/jendela hanya dipakai untuk koreksi state dalam browser dan tidak disalin ke
JSON harian. `sent_at`/`measured_at` adalah diagnostik; Agen tidak memakai keduanya
sebagai timestamp periode domain.

Field wajib divalidasi: versi dan tipe persis, `session_id` tidak kosong dan
terbatas, `sequence` positif dan monoton dalam satu sesi, browser termasuk
`chrome`/`edge`/`firefox`, serta struktur tab sesuai tipe. URL/title tidak boleh
menyebabkan payload melewati batas. Agen tidak membuka URL atau mengeksekusi isi
pesan.

Snapshot bersifat full state. Event baru menggantikan snapshot sebelumnya, sehingga
penutupan tab atau berhentinya Meet direpresentasikan dengan penghapusan entri.
Pengulangan sequence dalam sesi yang sama diabaikan sebagai duplikat. Sequence baru
boleh mulai lagi hanya bersama `session_id` baru.

## 5. Koneksi, Heartbeat, dan Reconnect

- Ekstensi memakai `runtime.connectNative`; satu port persisten per profil browser.
  `sendNativeMessage` per pergantian tab tidak digunakan karena dapat memulai proses
  host berulang kali.
- Native host menjaga koneksi pipe ke Agen dan menyalurkan snapshot. Bila pipe
  terputus, host mencoba kembali dengan bounded backoff tanpa memblokir pembacaan
  native messaging. Bila port browser terputus, host berhenti normal.
- Native host mengirim `ping` setiap 15 detik. Ekstensi menjawab dengan snapshot
  penuh terbaru; pesan ini sekaligus menjadi heartbeat dan resynchronization.
- Snapshot terbaru disimpan pada `storage.session` agar tersedia ketika background
  worker dimulai ulang, tetapi tidak dipertahankan sebagai arsip URL permanen.
  Event beruntun dikoaleskan; tidak ada antrean historis tanpa batas.
- Agen mencatat waktu penerimaan memakai elapsed clock yang dapat diuji. Snapshot
  aktif-tab dan Meet kedaluwarsa setelah 45 detik tanpa snapshot yang berhasil
  diteruskan. Agen restart selalu memulai dengan cache kosong.
- Putusnya koneksi segera menandai data sebagai tidak lagi terhubung. Data aktif-tab
  hanya dapat dipakai sampai TTL; sinyal Meet juga harus memiliki pengukuran segar
  menurut aturan bagian 6. Reconnect tidak menghidupkan kembali state lama tanpa
  snapshot baru.
- Interval adalah konstanta konfigurasi internal yang diuji, bukan pengaturan dari
  pesan ekstensi. Tiga heartbeat yang hilang berarti data dianggap kedaluwarsa.

Reconnect hanya menjamin state terakhir setelah komunikasi pulih. Pergantian tab
sementara ketika ekstensi/host/Agen tidak tersambung dapat hilang; protokol tidak
mengarang durasi historis dan tidak mengklaim zero data loss.

## 6. Pengukuran Meet

Content script dipasang hanya pada top frame `https://meet.google.com/*` dengan
`run_at: document_start`. Observer MAIN world mengakses objek `RTCPeerConnection`
yang dibuat halaman dan membaca `getStats()` secara berkala; jembatan isolated world
hanya meneruskan metadata boolean ke background.

- Sampel pertama menjadi baseline. Kenaikan `bytesSent` atau `packetsSent` pada
  `outbound-rtp` jenis audio/video menandakan pengiriman pada interval tersebut.
- Counter yang turun/reset, peer connection baru/ditutup, error `getStats`, atau
  sampel basi harus ditangani tanpa mempertahankan sinyal aktif selamanya.
- Pengukuran dilakukan tiap 5 detik ketika API tersedia. Background mengeluarkan
  entri yang lebih tua dari 20 detik dari `meet_tabs`. Agen juga menolak entri bila
  `sent_at - measured_at` melewati 20 detik; perbandingan ini memakai dua timestamp
  dari sumber browser yang sama, bukan mencampurkan timestamp browser ke timeline
  domain. Snapshot yang diterima tetap tunduk pada TTL penerimaan 45 detik.
- `tab.audible`, judul tab, dan keberadaan URL Meet saja tidak cukup. Statistik
  pengiriman lokal tidak membuktikan remote peserta menerima media.
- Tidak ada pembacaan frame, track content, SDP, identitas peserta, teks, atau isi
  percakapan yang dikirim. Hanya `tab_id`, URL Meet, boolean audio/video, dan waktu
  pengukuran yang keluar dari proses browser.

Pembungkusan API halaman harus mempertahankan perilaku asli dan menangani error
dengan diagnostik. Ketidakcocokan API/versi browser menghasilkan sinyal tidak
tersedia, bukan rapat fiktif. Tab Meet yang sudah terbuka sebelum instalasi manual
ekstensi harus dimuat ulang untuk memasang observer; instalasi terkelola sebelum
browser dimulai tidak memiliki keterbatasan ini.

## 7. Pesan Balasan dan Error

Native host/Agen dapat membalas dengan:

```json
{
  "protocol_version": 1,
  "type": "ack",
  "session_id": "01HF7Y2N6M2B6Y4D2Z7R4M5N8P",
  "sequence": 42,
  "accepted": true
}
```

`ping` hanya memuat versi, tipe, dan ID host. Error memakai `type: "error"`,
`accepted: false`, sequence bila dapat dibaca, serta kode mesin seperti
`invalid_message`, `agent_unavailable`, atau `stale_connection`. Pesan error tidak
menyalin URL/title. Kegagalan satu client tidak boleh menghentikan client browser
lain atau collector Agen.

## 8. Pemetaan ke Observasi Agen

- `chrome.exe`, `msedge.exe`, dan `firefox.exe` masing-masing hanya menerima
  `active_tab` dari browser yang cocok dan masih segar. Data untuk profil/browser
  lain tidak digunakan.
- Bila tidak ada Meet aktif dan browser menjadi foreground, tab aktif menjadi
  `browser_tab` dengan URL lengkap, judul, dan nama browser. Bila data tidak cocok
  atau kedaluwarsa, collector menghasilkan aktivitas aplikasi Win32 tanpa URL lama.
- Meet yang masih segar menjadi sinyal rapat global untuk mencegah idle. Observasi
  utama memakai `meeting_source: meet-streaming`, aplikasi browser, dan
  `meeting_url` dari tab Meet yang benar, bukan URL tab lain yang kebetulan aktif.
- Model JSON v1 hanya memiliki satu activity utama per observasi. Jika sumber rapat
  bersamaan, prioritasnya `zoom-mic-camera`, `meet-streaming`, lalu
  `capability-access-manager`. Hanya satu periode meeting utama dibuat; sumber lain
  tidak menambah durasi kedua.
- Timestamp observasi berasal dari Agen pada resolusi detik penuh. Koordinator,
  rollover, sanitizer privasi, aggregator, dan serializer Milestone 2 tetap dipakai.

## 9. Privasi, Batasan, dan Uji Kontrak

Mode privat tetap menghapus URL/judul sebelum agregasi/serialisasi. Ekstensi dan
transport hanya berada di perangkat lokal; tidak ada pengiriman ke server. Log
diagnostik tidak boleh berisi URL lengkap atau judul. Tidak ada host permission
`<all_urls>`; content script hanya untuk Meet.

v1 mendukung satu pengguna interaktif dan satu profil yang diamati per jenis
browser. Beberapa profil dengan proses yang sama tidak dapat dikorelasikan secara
andal ke foreground Win32. Incognito/private browsing, Remote Desktop,
fast-user-switching, dan rekonstruksi aktivitas selama komponen mati di luar cakupan.

Test kontrak minimal mencakup fragmentasi frame, beberapa frame sekaligus, UTF-8,
batas 1 MiB, EOF parsial, JSON/field tidak valid, duplikat sequence, sesi baru,
heartbeat, TTL, reconnect, cancellation, dan beberapa client. Test JavaScript
memakai fake tabs/port/stats untuk membuktikan full snapshot dan deteksi kenaikan
counter. Uji browser Windows nyata tetap diperlukan untuk DoD Tugas 3.
