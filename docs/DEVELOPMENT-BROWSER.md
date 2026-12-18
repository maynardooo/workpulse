# Pengembangan dan Uji Browser Windows — Milestone 3

> Dokumen ini hanya untuk pengembangan. Installer, policy force-install, ID publik
> final, dan registrasi produksi adalah Tugas 8. Checklist manual di bawah wajib
> sebelum DoD Tugas 3 dapat dinyatakan selesai.

## 1. Build

Dari root repository pada Windows dengan .NET 8 SDK dan Node LTS:

```powershell
& "$HOME\.dotnet\dotnet" build --configuration Debug
& "$HOME\.dotnet\dotnet" test --configuration Debug
node src/Extension/build.cjs
node --test tests/Extension.Tests/
```

Hasil ekstensi berada di `src/Extension/dist/{chrome,edge,firefox}`. Folder ini
merupakan artefak lokal dan tidak di-commit.

## 2. Muat Ekstensi Development

1. Chrome: buka `chrome://extensions`, aktifkan Developer mode, lalu **Load unpacked**
   dan pilih `src/Extension/dist/chrome`. Catat ID 32 karakter `a-p`.
2. Edge: buka `edge://extensions` dan lakukan hal yang sama untuk
   `src/Extension/dist/edge`. Catat ID yang berbeda bila ada.
3. Firefox: buka `about:debugging#/runtime/this-firefox`, pilih **Load Temporary
   Add-on**, lalu pilih `src/Extension/dist/firefox/manifest.json`. Manifest memakai
   ID development `monitoring-kantor@example.local`.

Jangan memuat folder source langsung; shared files hanya disalin oleh build ke `dist`.
Tab Meet yang sudah terbuka sebelum ekstensi dimuat harus di-reload agar observer
`document_start` terpasang.

## 3. Registrasi Native Host HKCU

Build native host lalu jalankan script dengan ID aktual dan path absolut executable:

```powershell
& "$HOME\.dotnet\dotnet" build src/MonitorAgent.NativeHost --configuration Debug
$hostExe = (Resolve-Path "src/MonitorAgent.NativeHost/bin/Debug/net8.0/MonitorAgent.NativeHost.exe").Path
powershell -ExecutionPolicy Bypass -File src/Extension/register-dev.ps1 `
  -ChromeExtensionId "GANTI_ID_CHROME_32_KARAKTER" `
  -EdgeExtensionId "GANTI_ID_EDGE_32_KARAKTER" `
  -NativeHostPath $hostExe
```

Script membuat manifest di `src/Extension/dev` dan registry di bawah HKCU untuk
Chrome, Edge, dan Firefox. Tidak diperlukan force-install untuk uji development.
Jangan memakai template pada `native-host/` apa adanya; path/ID harus diganti.

## 4. Jalankan Agen

Mode Debug mengintegrasikan observasi dan menulis snapshot lokal opt-in:

```powershell
& "$HOME\.dotnet\dotnet" run --project src/MonitorAgent --configuration Debug -- `
  --debug-output --output-dir "$env:LOCALAPPDATA\MonitoringKantor\Debug"
```

Build Release tanpa `--debug-output` hanya menjalankan receiver/validasi transport;
Release tidak menulis laporan dari Agen. Pengiriman Agen → Service tetap Tugas 6.
Log tidak boleh memuat URL lengkap atau judul.

## 5. Checklist Acceptance Manual

Lakukan pada satu profil per jenis browser dan catat bukti/hasilnya:

- [ ] **Chrome:** buka/ganti/navigasikan tab dengan query + fragment. Agen menerima
  URL lengkap, judul, dan `browser: chrome` yang benar.
- [ ] **Edge:** skenario yang sama menghasilkan `browser: edge`.
- [ ] **Firefox:** skenario yang sama menghasilkan `browser: firefox`.
- [ ] Penutupan tab atau kondisi tanpa tab mengirim `active_tab: null`; URL lama tidak
  dipakai kembali saat data kedaluwarsa atau foreground bukan browser tersebut.
- [ ] Halaman Meet tanpa pengiriman tidak langsung dianggap rapat. Saat outbound
  audio/video berjalan, `meet-streaming` muncul dan mencegah idle.
- [ ] Saat media berhenti/tab ditutup, sinyal hilang setelah state terbaru/freshness
  berakhir. Meet di background tidak menggandakan `meeting_seconds`.
- [ ] Putuskan/hidupkan kembali Agen atau native host. State lama kedaluwarsa,
  snapshot terbaru pulih, dan tidak ada instance collector Agen tambahan.
- [ ] Dengan `--privacy-mode`, URL/judul/`meeting_url` tidak muncul pada snapshot JSON.
- [ ] Semua test otomatis Debug/Release dan Node lulus; CI branch hijau setelah push
  yang disetujui.

Hasil: **BELUM DINILAI**. Centang dan catat tanggal/hasil aktual sebelum menyatakan
DoD Tugas 3 selesai. Force-install, ACL, dan laporan Service bukan bagian checklist.

## 6. Hapus Registrasi Development (Opsional)

```powershell
Remove-Item -Recurse -Force "HKCU:\Software\Google\Chrome\NativeMessagingHosts\id.monitoring.kantor.agent"
Remove-Item -Recurse -Force "HKCU:\Software\Microsoft\Edge\NativeMessagingHosts\id.monitoring.kantor.agent"
Remove-Item -Recurse -Force "HKCU:\Software\Mozilla\NativeMessagingHosts\id.monitoring.kantor.agent"
```
