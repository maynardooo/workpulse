# ARCHITECTURE — Aplikasi Monitoring Kantor (PLACEHOLDER)

> **Dokumen ini sengaja masih kosong.**
>
> Sesuai standar proyek (documentation-first), `docs/ARCHITECTURE.md` ditulis
> oleh Cline di **Plan Mode** dengan **Reasoning Effort High**, dan **disetujui
> dulu sebelum coding apa pun**. Jangan isi dokumen ini sekarang — isi desainnya
> diputuskan pada sesi perencanaan (Milestone 1 / Tugas 1–2 rencana).
>
> Isi yang direncanakan:
>
> - Diagram arsitektur Mermaid (`graph TD` / `sequenceDiagram`) yang menggambarkan
>   batas kepercayaan (Trust Boundary) antara Session 0 (Service) dan User Session
>   (Agent), plus Ekstensi browser sebagai komponen ketiga.
> - Spesifikasi protokol komunikasi lokal: Agen → Service via Windows Named Pipe
>   (termasuk format pesan dan validasi), dan Ekstensi → Agen via native messaging /
>   loopback lokal.
> - Skema data JSON harian (lihat `docs/JSON-SCHEMA.md` — kontrak final v1).
> - Keputusan keamanan: akun pegawai biasa (bukan admin), Service hanya bisa
>   dihentikan admin, folder data admin-only, tanpa driver kernel.
