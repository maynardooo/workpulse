# Berkontribusi — Aplikasi Monitoring Kantor

## Alur kerja

1. Kerjakan sesuai **Milestone** yang sedang berjalan (lihat `.clinerules`).
   Jangan melompat ke milestone berikutnya sebelum milestone saat ini
   disetujui.
2. Buat branch dari `main`: `feature/<nama-fitur>` atau `fix/<nama-bug>`.
3. Satu commit per langkah logis, dengan **Conventional Commits**:
   - `docs:` — SRS, Arsitektur, README, dan dokumen lain.
   - `chore:` — inisialisasi proyek, CI/CD, `.gitignore`, build scripts.
   - `feat:` — fitur/modul baru.
   - `test:` — penambahan atau perbaikan unit test.
   - `refactor:` — perbaikan struktur tanpa mengubah perilaku.
4. Sebelum membuka pull request: `dotnet build` dan `dotnet test` harus lolos.
5. Jangan push langsung ke `main` tanpa persetujuan.

## Aturan kode

- Documentation-first: SRS + Arsitektur di Plan Mode, disetujui dulu
  sebelum coding (lihat `.clinerules`).
- Jangan menelan exception (catch kosong dilarang); sertakan konteks.
- Setiap modul baru wajib disertai unit test xUnit.
- Hanya Windows; tidak ada dependensi server/dashboard di tahap ini.
