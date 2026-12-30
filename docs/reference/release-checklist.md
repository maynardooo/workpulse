---
layout: default
title: Checklist rilis
parent: Referensi
nav_order: 6
---

# Checklist rilis (maintainer)

Checklist ini dipakai maintainer sebelum membuat tag rilis dan
sesudahnya. Urutan: siapkan artefak → tag → verifikasi publikasi →
verifikasi artefak → nyatakan rilis.

## Sebelum tag `vX.Y.Z`

- [ ] Semua gate hijau di `main`: tes server, tes Service, format.
- [ ] `CHANGELOG.md`: pindahkan isi `[Unreleased]` ke
      `## [X.Y.Z] - <tanggal tag>` (Keep a Changelog).
- [ ] `manifest.version == X.Y.Z` dan
      `min_service_version <= <versi Service rilis>` untuk paket Agent
      yang akan diterbitkan.
- [ ] Tidak ada file internal, IP LAN, path mesin pribadi, nama
      internal, atau jejak alat bantu di repo dan history-nya.
      Periksa dengan grep sebelum tag (lihat
      [CONTRIBUTING.md](../../CONTRIBUTING.md)).
- [ ] `.env` tidak pernah ter-commit; `.env.example` hanya placeholder.

## Menerbitkan paket Agent untuk rilis X.Y.Z

Paket Agent (zip) dibuat dari source tag rilis, lalu diunggah lewat
dashboard ([Panduan: update Agent lewat upload](../how-to/update-agent.md)):

1. Publish Agent SAJA, self-contained win-x64, dengan stempel versi
   X.Y.Z:
   `dotnet publish src/WorkPulse.Agent -c Release -r win-x64 --self-contained
   /p:Version=X.Y.Z /p:AssemblyVersion=X.Y.Z /p:FileVersion=X.Y.Z
   -o /tmp/wp-agent-X.Y.Z`
2. Zip isi publish (top level: WorkPulseAgent.exe + runtime) menjadi
   `/tmp/WorkPulseAgent.zip`; hitung `SHA=$(sha256sum ...)` dan
   `SIZE=$(stat -c%s ...)`.
3. Di dashboard (PC & Agent): unggah zip + versi X.Y.Z + SHA-256,
   klik Verifikasi (harus berhasil), lalu Update Now.
4. Periksa manifest yang diterbitkan:

   ```json
   {
     "version": "X.Y.Z",
     "published_at": "<tanggal-publish-ISO-8601>",
     "agent": {
       "version": "X.Y.Z",
       "url": "/client/updates/package/X.Y.Z",
       "sha256": "<sha256-dari-langkah-2>",
       "size_bytes": "<ukuran-byte-dari-langkah-2>"
     },
     "service": { "version": "X.Y.Z", "requires_msi": true },
     "min_service_version": "X.Y.Z"
   }
   ```

## Tag dan publikasi otomatis

- [ ] Buat tag `vX.Y.Z` (SemVer, tanpa suffix prerelease untuk rilis
      final) dan push. Tag `v*` memicu:
  - Workflow Docker: publish image `ghcr.io/maynardooo/workpulse-server:X.Y.Z`
    (+ `latest` bila bukan prerelease) ke GHCR.
  - Workflow CI `build-msi`: build MSI `WorkPulse-X.Y.Z-x64.msi` +
    checksum SHA-256, lampirkan ke GitHub Release.
- [ ] Prerelease (`vX.Y.Z-rc.N`) TIDAK membangun MSI (ProductVersion
      Windows Installer harus tiga komponen numerik) — hanya image
      server yang dipublish.

## Sesudah publikasi

- [ ] **GHCR (publish pertama saja):** atur visibilitas package
      `workpulse-server` menjadi **Public** di
      `github.com/users/maynardooo/packages/container/workpulse-server/settings`.
      Sekali publik, package tidak bisa dibuat privat lagi.
- [ ] Verifikasi `docker compose pull` menarik image X.Y.Z dari GHCR
      di mesin bersih (tanpa login).
- [ ] Verifikasi Release berisi MSI + `.sha256`; checksum cocok.
- [ ] Verifikasi MSI X.Y.Z terinstal di PC uji dan Agent melapor.
- [ ] Verifikasi upload Agent lolos alur Verifikasi → Update Now.
- [ ] Verifikasi Check-for-updates server di Pengaturan menampilkan
      versi yang benar.
- [ ] Verifikasi situs docs (GitHub Pages) ter-build dari `docs/`.
- [ ] Sesudah deploy server rilis: cek log Service client — tidak
      boleh ada lagi baris `WP-UPD-005`.
- [ ] Client X.Y.Z yang mengecek update harus mendapat penawaran
      Agent X.Y.Z (atau "tidak diperlukan" bila sudah X.Y.Z), bukan
      penolakan.

## Migrasi client pra-rilis 1.0.44–1.0.48

Client pra-rilis 1.0.44–1.0.48 pindah ke 1.0.0 lewat **satu install MSI
manual**, bukan lewat update server. Alasannya: `MajorUpgrade` MSI
menolak downgrade numerik (1.0.0 < 1.0.44 dari sudut Windows
Installer) — jadi uninstall dulu versi pra-rilisnya, lalu install MSI
1.0.0. Sesudah itu client 1.0.0 mendapat update Agent berikutnya
lewat server seperti biasa.

## Pengaturan repo (sekali, saat repo baru dibuat)

- [ ] CodeQL aktif.
- [ ] Dependabot aktif (termasuk update action SHA-pin).
- [ ] Secret scanning + push protection aktif.
- [ ] GitHub Pages: sumber diatur ke **GitHub Actions**.
- [ ] Workflow permissions seminimal mungkin; `packages: write`
      hanya di job publish Docker.
