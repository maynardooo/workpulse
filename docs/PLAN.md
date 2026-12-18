# PLAN — Finalisasi JSON Harian v1

## Tujuan
Menetapkan struktur JSON harian sebagai v1 dengan kontrak yang konsisten,
contoh yang valid, dan empat keputusan terbuka yang telah disepakati.

## Keputusan
- Username Windows tetap dicatat pada `user`; v1 mengasumsikan satu pengguna
  interaktif utama per PC per hari.
- `boot` tetap menjadi state tersendiri dan tidak dihitung sebagai aktivitas.
- Nama file menggunakan `YYYY-MM-DD.json` berdasarkan tanggal lokal PC.
- Data disimpan di `C:\ProgramData\MonitoringKantor\Data\`; installer membuat
  folder dengan akses hanya untuk `SYSTEM` dan `Administrators`.
- `monotonic_ms` dan urutan event adalah mekanisme internal Service, bukan
  field output JSON v1.
- Mode privasi menghilangkan judul, URL, URL rapat, dan dokumen serta mengosongkan
  agregat URL dan dokumen.

## Berkas yang Diubah
- `docs/JSON-SCHEMA-DRAFT.md` → `docs/JSON-SCHEMA.md`
- `docs/example-2026-12-18.json`
- `README.md`
- `docs/ARCHITECTURE.md` (hanya referensi skema)

## Langkah
1. Finalkan status, versi, aturan privasi, dan keputusan v1 pada dokumen skema.
2. Selaraskan contoh JSON dan hapus field yang tidak termasuk kontrak.
3. Perbarui referensi dokumen.
4. Validasi sintaks JSON, durasi, kontinuitas state, dan agregat contoh.

## Risiko dan Mitigasi
- Perubahan makna state dapat menggandakan durasi: boot tetap terpisah dari active.
- Data pribadi dapat bocor melalui judul: semua field judul juga tunduk pada privasi.
- Implementasi internal dapat mengunci format output: monotonic clock tidak diekspor.

## Verifikasi
Contoh harus dapat diparse, setiap durasi harus sama dengan `end - start`,
`state_periods` harus kontinu dan berjumlah 86400 detik, serta total aktivitas,
aplikasi, URL, dokumen, dan rapat harus konsisten.
