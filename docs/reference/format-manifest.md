---
layout: default
title: Format manifest
parent: Referensi
nav_order: 3
---

# Format manifest

Manifest update Agent adalah data server, bukan kode repo: ia dibaca
dari disk (`<data>/updates/manifest.json`) dan tidak ikut
ter-version di Git. Client membaca manifest lewat
`GET /client/updates/manifest` (Bearer) untuk tahu apakah ada Agent
baru.

## Contoh

```json
{
  "version": "1.0.0",
  "published_at": "2026-12-31T10:00:00Z",
  "agent": {
    "version": "1.0.0",
    "url": "/client/updates/package/1.0.0",
    "sha256": "<64 karakter hex>",
    "size_bytes": 37000000
  },
  "service": { "version": "1.0.0", "requires_msi": true },
  "min_service_version": "1.0.0"
}
```

## Field

| Field | Wajib | Keterangan |
|---|---|---|
| `version` | Ya | Versi manifest — harus bisa di-parse sebagai `System.Version` |
| `published_at` | Tidak | String tanggal publish (ISO 8601) |
| `agent.version` | Tidak | Versi Agent yang ditawarkan |
| `agent.url` | Ya | URL paket, tidak boleh kosong |
| `agent.sha256` | Ya | SHA-256 paket, 64 karakter hex |
| `agent.size_bytes` | Tidak | Ukuran paket (byte, ≥ 0) |
| `service.version` | Tidak | Versi Service rilis ini |
| `service.requires_msi` | Tidak | Boolean — apakah update ini butuh MSI |
| `min_service_version` | Tidak | Versi Service minimum yang boleh memasang Agent ini |

## Aturan validasi

- `min_service_version` **tidak boleh lebih tinggi dari versi Agent
  yang ditawarkan** (`agent.version` bila ada, kalau tidak `version`).
  Server menolak manifest seperti itu (WP-UPD-005 di sisi client,
  WP-UPD-007 bila manifest korup saat reload).
- Setiap rilis (tag `vX.Y.Z`) menerbitkan manifest dengan
  `version = X.Y.Z`.
- `min_service_version` = versi Service rilis itu — atau lebih rendah
  bila Agent baru memang kompatibel dengan Service lama, tapi tidak
  pernah lebih tinggi dari Service yang dirilis bersamaan.

## Layout paket di disk

```
<data>/updates/
  manifest.json                  <- manifest aktif
  1.0.0/
    WorkPulseAgent.zip           <- paket Agent versi 1.0.0
    manifest.json                <- salinan manifest saat versi ini diterbitkan
  1.0.1/
    WorkPulseAgent.zip
    manifest.json
```

Paket versi lama tetap tersimpan di disk. Tersimpannya paket lama
**tidak** berarti PC yang sudah di versi baru bisa diturunkan lewat
manifest: server hanya menawarkan manifest yang lebih baru dari
versi PC, dan client menolak versi yang tidak lebih baru dari yang
terpasang. Lihat [Panduan: rollback update Agent](../how-to/rollback-agent.md).

## Menerbitkan manifest baru

Jangan tulis `manifest.json` manual bila tidak perlu. Cara yang
didukung adalah upload lewat dashboard
([Panduan: update Agent lewat upload](../how-to/update-agent.md)):
unggah zip + versi + SHA-256, verifikasi, lalu Update Now — server
yang menulis manifest secara atomik dan memuat ulangnya.

Muat ulang manual tanpa restart (sesudah memperbaiki manifest di
disk): klik "Muat ulang manifest" di kartu Update Agent, atau
`POST /admin/updates/reload` (sesi admin + CSRF). Jawaban:
`{"ok":true,"version":"1.0.0"}`; manifest tidak valid → 500
WP-UPD-007.

## Paket bertanda tangan

Di dalam zip ada `META-INF/workpulse-update.json` (schema, product, kind
`update`/`rollback`, version, sequence monoton, min_service_version,
issued_at, expires_at, key_id, daftar file + size + sha256) dan
`META-INF/workpulse-update.sig` (ECDSA P-256, 64 byte P1363, atas
`WorkPulse.AgentUpdate.v1\n` + byte payload persis). Manifest HTTP hanya
kurir; kebenaran keamanan ada di tanda tangan paket.
