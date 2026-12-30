# Berkontribusi — WorkPulse

## Alur kerja

1. Buat branch dari `main`: `feature/<nama-fitur>` atau `fix/<nama-bug>`.
2. Satu commit per langkah logis, dengan
   [Conventional Commits](https://www.conventionalcommits.org/):
   - `feat:` — fitur/modul baru.
   - `fix:` — perbaikan bug.
   - `docs:` — README, dokumen, dan CHANGELOG.
   - `test:` — penambahan atau perbaikan unit test.
   - `refactor:` — perbaikan struktur tanpa mengubah perilaku.
   - `ci:` — workflow, build, dan rilis.
   - `chore:` — inisialisasi proyek, `.gitignore`, build scripts.
3. Buka pull request kecil — satu PR untuk satu perubahan. PR besar
   yang mencampur fitur, refactor, dan docs akan diminta dipecah.
4. Jangan push langsung ke `main` tanpa persetujuan.
5. Bila perilaku berubah, perbarui juga docs dan CHANGELOG di PR yang
   sama.

## Sebelum membuka pull request

Semua gate ini harus hijau:

```bash
# Server (.NET 10)
dotnet test server/WorkPulse.Server.sln -c Release
dotnet format server/WorkPulse.Server.sln --verify-no-changes

# Client Windows (Service + Agent + Core)
dotnet test workpulse.sln -c Release
dotnet format workpulse.sln --verify-no-changes
```

Catatan: build MSI (WiX) hanya jalan di Windows; jangan tambahkan
proyek installer ke `workpulse.sln` — itu akan merusak CI Linux.

## Aturan kode

- Jangan menelan exception (catch kosong dilarang); sertakan konteks
  saat log atau membungkus ulang exception.
- Setiap modul baru wajib disertai unit test xUnit.
- Client hanya Windows; server Linux/Docker; dashboard statis.
- Jangan menulis nama orang, alamat IP LAN, path mesin pribadi, atau
  jejak alat bantu ke dalam kode, komentar, docs, atau commit message.
  Rilis ini bersih dari hal-hal itu — jaga supaya tetap bersih.
- Jangan commit file `.env`, token, kata sandi, atau kunci apa pun.
  Secret dipindai otomatis di CI; file `.env` sudah di-`.gitignore`.

## Melaporkan bug dan mengusulkan fitur

Gunakan template issue di `.github/ISSUE_TEMPLATE/` (bug report /
feature request). Sertakan versi WorkPulse, langkah reproduksi, dan
log yang relevan — tanpa data pribadi atau kredensial.
