# Discovery LAN — server menemukan client sendiri

## Ide
Client mengumumkan dirinya lewat **UDP broadcast** di LAN setiap 60 detik,
supaya server menemukannya tanpa enrollment dulu. Server mencatat setiap
pengumuman di tabel `discovered_clients` dan menyajikannya di
`GET /clients/discovered` (dengan flag `enrolled`).

**Discovery = siapa yang ADA. Token = siapa yang BOLEH upload.**
Keduanya lapisan yang berbeda, sengaja tidak dicampur:
- Client yang terdeteksi tapi belum di-enroll **terlihat** di server, tapi
  upload-nya tetap ditolak (401) sampai admin meng-enroll-nya sekali
  (`WorkPulseService.exe enroll ...`).
- Auto-approve (server menerbitkan token otomatis saat pertama melihat
  client) adalah keputusan terpisah yang BELUM diambil — jangan dibangun
  sebelum Toshi memutuskannya.

## Datagram pengumuman (UDP, JSON snake_case, maks 2048 byte)
```json
{"protocol_version":1,"client_id":"11111111-2222-3333-4444-555555555555","hostname":"DESKTOP-MI9EAOU","version":"1.0.0.0","uploader_enabled":false}
```
Aturan validasi (sama persis di client dan server — keduanya punya salinan
parser sendiri; ubah keduanya kalau format berubah):
- `protocol_version` harus 1; `client_id` harus GUID; `hostname` 1–64 karakter
  tanpa karakter kontrol; `version` 1–32 karakter; `uploader_enabled` harus
  boolean. Field tambahan diabaikan (forward compat). Datagram yang tidak
  valid diabaikan diam-diam, bukan error — LAN bisa berisi traffic UDP lain.

## Client (Service)
- `DiscoveryWorker` (BackgroundService): loop umumkan → tunggu interval.
  Jalan terpisah dari uploader — client yang belum di-enroll tetap
  mengumumkan dirinya. Non-Windows → nonaktif; `Discovery:Enabled=false` →
  nonaktif; exception per iterasi ditangkap (tidak pernah menjatuhkan Service).
- `DiscoveryAnnouncer`: membangun datagram + mengirim ke alamat broadcast
  tiap interface LAN yang layak: interface harus Up, bukan loopback, bukan
  Tailscale (nama/deskripsi mengandung "tailscale" — tailnet bukan LAN),
  punya alamat IPv4 unicast. Alamat broadcast dihitung dari alamat + netmask.
- `ClientIdentityStore`: identitas stabil per PC (GUID), berkas
  `C:\ProgramData\WorkPulse\client.json` (atau `Discovery:IdentityFile`).
  Dibuat sekali saat pertama jalan; rusak → dibuat baru. Enrollment dengan
  client_id GUID **menimpa** berkas ini, supaya server hanya melihat SATU
  identitas per PC. Enrollment dengan client_id bukan GUID tidak menyentuh
  berkas ini (discovery tetap memakai id buatannya sendiri).
- `DiscoveryAnnouncement`: model + parser (dipakai juga oleh tes).

## Server
- `DiscoveryListener` (BackgroundService): `UdpClient` di `0.0.0.0:5198`,
  loop `ReceiveAsync`, upsert ke `discovered_clients`. Kalau port tidak bisa
  dibuka (mis. sudah dipakai instance lain saat tes), listener mencatat
  Warning dan nonaktif — server HTTP tetap jalan.
- `SqliteStorage`: tabel `discovered_clients`
  (`client_id` PK, `hostname`, `lan_ip`, `version`, `first_seen`, `last_seen`);
  upsert mempertahankan `first_seen`, memperbarui `last_seen`.
- `GET /clients/discovered`: daftar client terdeteksi, diurutkan `last_seen`
  terbaru dulu, tiap baris membawa `enrolled` (true kalau `client_id` ada di
  `tokens.json`).

## Konfigurasi client (`appsettings.json`, section `Discovery`)
| Kunci | Default | Arti |
|---|---|---|
| `Enabled` | `true` | Discovery aktif |
| `Port` | `5198` | Port UDP broadcast + listener server |
| `IntervalSeconds` | `60` | Jeda antar pengumuman (10–3600) |
| `IdentityFile` | `""` → `C:\ProgramData\WorkPulse\client.json` | Berkas identitas client |

## Konfigurasi server (env var)
| Env var | Default | Arti |
|---|---|---|
| `WORKPULSE_DISCOVERY_PORT` | `5198` | Port UDP listener |
| `WORKPULSE_DISCOVERY_ENABLED` | `true` | Listener aktif |

## Docker / joey
Container **harus** menerima broadcast LAN — network bridge Docker TIDAK
meneruskan broadcast ke container. Karena itu compose di joey memakai
`network_mode: host` (dan `ASPNETCORE_URLS=http://+:5199` supaya port HTTP
tetap 5199 di host, tanpa konflik 8080). Cek port di joey sebelum up:
`ss -uln | grep 5198` dan `ss -ltn | grep 5199` harus kosong.

## Tes
- Client (`tests/WorkPulse.Service.Tests/DiscoveryTests.cs`): parse (termasuk
  vektor yang sama dengan tes server), broadcast target (loopback/down/
  Tailscale dikecualikan, broadcast /24, /25, /16), identitas (stabil,
  `Set`, berkas rusak → dibuat baru, `Set` menolak non-GUID), announcer
  UDP nyata ke listener loopback, worker (nonaktif → log + kembali;
  aktif → datagram diterima).
- Server (`tests/WorkPulse.Server.Tests/DiscoveryTests.cs`): parse (vektor
  yang sama), listener (datagram valid → baris muncul; datagram tidak valid
  → tidak ada baris; pengumuman kedua → `last_seen` bergerak, tetap 1 baris;
  konflik bind → `StartAsync` tidak throw), endpoint (seed 2 baris →
  `GET /clients/discovered` mengembalikan keduanya dengan `enrolled`
  true/false yang benar).
- E2E manual (viculus): server asli di :5199 + datagram UDP dikirim ke
  :5198 → `GET /clients/discovered` menampilkan client.
