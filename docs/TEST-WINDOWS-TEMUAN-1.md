# Rencana Uji Windows untuk Temuan 1 (Sleep/Hibernate/Shutdown)

## Tujuan
Memverifikasi bahwa `SystemEvents.PowerModeChanged` dan `SystemEvents.SessionEnding`
berfungsi dengan benar di Windows Service Session 0 (.NET 8), sehingga:
- Sleep → menulis `sleep_hibernate` marker
- Wake → memulihkan state sebelum sleep
- Shutdown → menulis interval terakhir + `shutdown` marker (dur=0)

## Prasyarat
- Windows 10/11 dengan .NET 8 runtime
- WorkPulse Service terinstall dan berjalan sebagai Windows Service
- Agent berjalan di sesi user console

## Langkah Uji

### 1. Sleep / Wake Test
```
a. Pastikan Service berjalan, Agent terhubung, ada aktivitas (mis. Chrome di foreground)
b. Catat waktu sebelum sleep: T_sleep_start
c. Sleep laptop (tutup lid / Start → Sleep)
d. Tunggu 30-60 detik
e. Wake laptop (buka lid / tekan power)
f. Catat waktu setelah wake: T_wake_end
g. Buka JSONL hari ini: C:\ProgramData\WorkPulse\Data\activity_YYYY-MM-DD.jsonl
```

**Expected JSONL:**
```json
{"start":"...","end":"T_sleep_start","dur":...,"state":"active_app","app":"chrome.exe","title":"..."}
{"start":"T_sleep_start","end":"T_wake_end","dur":...,"state":"sleep_hibernate","app":"SYSTEM","title":"System Sleep"}
{"start":"T_wake_end","end":"...","dur":...,"state":"active_app","app":"chrome.exe","title":"..."}
```

**Validasi:**
- [ ] Ada baris `sleep_hibernate` dengan `app":"SYSTEM"`
- [ ] `start` sleep ≈ T_sleep_start (±5 detik)
- [ ] `end` sleep = `start` wake ≈ T_wake_end (±5 detik)
- [ ] Interval `active_app` SEBELUM sleep tidak mencakup waktu sleep
- [ ] Interval `active_app` SETELAH wake mulai di T_wake_end
- [ ] Tidak ada tumpang tindih (overlap) timestamp

### 2. Shutdown Test
```
a. Pastikan Service berjalan, ada aktivitas
b. Catat waktu sebelum shutdown: T_shutdown
c. Shutdown Windows (Start → Shutdown / `shutdown /s /t 0`)
d. Tunggu PC mati total
e. Hidupkan kembali PC
f. Buka JSONL hari sebelumnya (tanggal shutdown)
```

**Expected JSONL (akhir file):**
```json
{"start":"...","end":"T_shutdown","dur":...,"state":"active_app","app":"...","title":"..."}
{"start":"T_shutdown","end":"T_shutdown","dur":0,"state":"shutdown","app":"SYSTEM","title":"System Shutdown"}
```

**Validasi:**
- [ ] Ada baris `shutdown` dengan `dur":0`
- [ ] Interval terakhir sebelum shutdown ditulis dengan `end` = T_shutdown
- [ ] File JSONL tidak corrupt / tidak terpotong di tengah baris

### 3. Hibernate Test (opsional)
```
a. Enable hibernate: `powercfg /h on`
b. Hibernate (Start → Hibernate / `shutdown /h`)
c. Wake
d. Validasi sama seperti Sleep test
```

## Troubleshooting

### Jika `sleep_hibernate` / `shutdown` TIDAK muncul:
1. Cek log Service: `C:\ProgramData\WorkPulse\Logs\Service\workpulse-service-*.log`
2. Cari: `PowerModeChanged`, `SessionEnding`, `OnSystemSleep`, `OnSystemShutdownAsync`
3. Jika log tidak ada event tersebut → `SystemEvents` tidak jalan di Session 0

### Fallback (jika SystemEvents gagal):
Gunakan mekanisme service-native:
- Override `ServiceBase.OnPowerEvent` (Suspend/Resume)
- Override `ServiceBase.OnShutdown`  
- Override `ServiceBase.OnSessionChange` dengan `CanHandleSessionChangeEvent = true`

Lihat desain fallback di `docs/ARCHITECTURE.md` bagian "Power Event Handling".

## Catatan Teknis

### .NET 8 SystemEvents di Session 0
Sejak .NET 6 (PR #53467), `SystemEvents` otomatis membuat hidden window + message loop thread
saat subscription pertama. Di .NET 8, ini **harusnya** jalan di Windows Service Session 0.

Namun dokumentasi Microsoft menyatakan: "In a Windows service, unless a hidden form is used or
the message pump has been started manually, this event will not be raised."

**Kesimpulan:** Di .NET 8, `SystemEvents` MUNGKIN jalan tapi tidak dijamin. Uji di Windows wajib.

### Sumber Waktu Event
MonitorWorker menggunakan `DateTimeOffset.Now` saat event diterima (bukan WTSLogonTime yang basi).
Ini memperbaiki Temuan 5 (timestamp mundur).

## Checklist Akhir
- [ ] Sleep test passed
- [ ] Wake test passed  
- [ ] Shutdown test passed
- [ ] JSONL valid (bisa di-parse, tidak corrupt)
- [ ] Tidak ada overlap timestamp
- [ ] Log Service mencatat event power/session