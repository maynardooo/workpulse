/* WorkPulse — mesin kategori produktivitas (SATU tempat).
   Dipakai halaman Laporan (laporan.js) dan Dashboard utama (app.js).
   Tanpa dependensi; bisa diuji dengan node (module.exports) maupun di
   browser (window.WorkPulseCategory).
   Aturan dibaca dari GET /rules (disimpan di SQLite server, di-seed default
   v1 saat pertama start; admin mengubahnya lewat UI/POST /rules).
   Kategori dihitung saat tampil — TIDAK pernah disimpan ke JSONL (DESAIN 1.1).

   Urutan pencocokan (DESAIN 3.1), yang pertama cocok menang:
     1) state Sistem (Boot/Terkunci/Tidur/Shutdown) -> kategori sistem.
        Flag rapat TIDAK mengalahkan Terkunci/Tidur/Boot (DESAIN 3.1 langkah 1).
     2) flag meeting menyala -> "Rapat" (state Aktif maupun Idle).
     3) flag media menyala DAN aplikasi foreground adalah aplikasi media
        -> "Media". Tanpa flag, Media selalu 0 (Fase 1: SMTC belum ada).
     4) whitelist pelatihan cocok -> "Pelatihan" (dihitung sebagai kerja).
        Whitelist v1 KOSONG -> tidak ada yang cocok.
     5) aturan domain (URL tab, butuh ekstensi browser) -> Kerja/Non-kerja.
     6) aturan judul — HANYA pola judul khas : judul mengandung "Sistem Informasi Pemerintahan Daerah"
        -> Kerja (fallback SIPD tanpa ekstensi); judul mengandung "YouTube"
        -> Non-kerja. Pencocokan judul BUKAN jalan umum untuk semua tab.
     7) aturan aplikasi (exe, case-insensitive) -> Kerja/Non-kerja/Netral.
     8) tidak ada yang cocok -> "belum-dikategorikan".
        Dipilih "Belum dikategorikan" (bukan "Netral (tab tak diketahui)")
        untuk browser tanpa petunjuk apa pun: tab yang tidak dikenal bisa
        kerja bisa bukan — menyembunyikannya sebagai Netral akan menutupi
        kekurangan aturan. "Belum dikategorikan" tampil mencolok supaya
        admin melengkapi aturannya (DESAIN 3.1 langkah 5).

   Browser tanpa URL TIDAK ditebak kerja: chrome.exe tanpa URL yang judulnya
   mengandung "YouTube" -> Non-kerja; chrome.exe tanpa petunjuk apa pun
   -> "Belum dikategorikan".

   State interval: angka dari /timeline (0 Boot, 1 Idle, 2 Aktif,
   3 Terkunci, 4 Tidur, 5 Shutdown); string ("active_app", dst) juga
   diterima secara defensif. */
(function (global) {
  "use strict";

  var DEFAULT_LABELS = {
    "kerja": "Kerja", "rapat": "Rapat", "pelatihan": "Pelatihan",
    "media": "Media", "non-kerja": "Non-kerja", "netral": "Netral",
    "belum-dikategorikan": "Belum dikategorikan",
    "idle": "Tidak aktif", "terkunci": "Terkunci", "tidur": "Tidur",
    "boot": "Boot/Login", "shutdown": "Shutdown"
  };
  var DEFAULT_MEDIA_APPS = [
    "chrome.exe", "msedge.exe", "firefox.exe", "brave.exe", "opera.exe",
    "vlc.exe", "wmplayer.exe", "spotify.exe"
  ];
  var SYSTEM_BY_STATE = { 0: "boot", 3: "terkunci", 4: "tidur", 5: "shutdown" };
  var STRING_STATE = {
    "boot_login_screen": 0, "boot": 0,
    "desktop_idle": 1, "idle": 1,
    "active_app": 2, "active": 2,
    "locked": 3, "sleep_hibernate": 4, "sleep": 4,
    "shutdown": 5
  };
  var ACTIVE_CATEGORIES = ["kerja", "rapat", "pelatihan", "media", "non-kerja", "netral", "belum-dikategorikan"];

  function labelsOf(rules) {
    return (rules && rules.categoryLabels) || DEFAULT_LABELS;
  }
  function labelOf(rules, category) {
    return labelsOf(rules)[category] || category;
  }
  function normalizeState(state) {
    if (typeof state === "number" && isFinite(state)) return state;
    if (typeof state === "string") {
      var s = state.trim().toLowerCase();
      if (s in STRING_STATE) return STRING_STATE[s];
      var n = parseInt(s, 10);
      if (!isNaN(n)) return n;
    }
    return null;
  }
  function durOf(iv) {
    if (typeof iv.dur === "number" && isFinite(iv.dur) && iv.dur >= 0) return Math.round(iv.dur);
    if (iv.start && iv.end) {
      var d = Math.round((new Date(iv.end).getTime() - new Date(iv.start).getTime()) / 1000);
      return d > 0 ? d : 0;
    }
    return 0;
  }
  function lower(s) { return String(s == null ? "" : s).toLowerCase(); }
  function hasMeetingFlag(iv) {
    var m = iv.meeting;
    if (m === true) return true;
    if (m && typeof m === "object") return m.in_meeting === true || m.inMeeting === true || m.active === true;
    return false;
  }
  function hasMediaFlag(iv) {
    var m = iv.media;
    if (m === true) return true;
    if (m && typeof m === "object") return m.playing === true || m.media_playing === true;
    return false;
  }
  function hostOf(url) {
    if (!url) return "";
    try { return new URL(String(url)).hostname.toLowerCase(); }
    catch (e) { return lower(url); }
  }
  function domainMatches(host, domain) {
    var d = lower(domain);
    return !!host && (host === d || host.slice(-d.length - 1) === "." + d);
  }
  function appRuleMap(rules) {
    var map = {};
    var list = (rules && rules.appRules) || [];
    for (var i = 0; i < list.length; i++) {
      if (list[i] && list[i].app) map[lower(list[i].app)] = list[i].category;
    }
    return map;
  }
  function whitelistHit(iv, rules) {
    var wl = (rules && rules.trainingWhitelist) || {};
    var url = iv.url || "";
    var title = iv.title || "";
    var host = hostOf(url);
    var urls = wl.urls || [];
    for (var i = 0; i < urls.length; i++) if (url && String(url) === String(urls[i])) return true;
    var domains = wl.domains || [];
    for (var j = 0; j < domains.length; j++) if (domainMatches(host, domains[j])) return true;
    var channels = wl.channels || [];
    for (var k = 0; k < channels.length; k++) {
      if (title && lower(title).indexOf(lower(channels[k])) !== -1) return true;
    }
    return false;
  }

  /* Kategorikan SATU interval. Mengembalikan { category, label, reason }.
     `category` adalah kunci mesin ("kerja", "non-kerja", "belum-dikategorikan",
     "idle", "terkunci", dst); `label` teks tampilannya. */
  function categorize(iv, rules) {
    iv = iv || {};
    rules = rules || {};
    var state = normalizeState(iv.state);
    var app = lower(iv.app);
    var title = String(iv.title == null ? "" : iv.title);
    var unknown = (rules && rules.unknownBrowserTabCategory) || "belum-dikategorikan";

    // 1) State sistem — bukan penilaian, tampil terpisah.
    if (state !== null && SYSTEM_BY_STATE[state]) {
      var sys = SYSTEM_BY_STATE[state];
      return { category: sys, label: labelOf(rules, sys), reason: "state-" + sys };
    }
    // 2) Flag rapat — Aktif maupun Idle (rapat sambil mendengarkan tetap rapat).
    if (hasMeetingFlag(iv)) {
      return { category: "rapat", label: labelOf(rules, "rapat"), reason: "flag-rapat" };
    }
    // 3) Flag media + aplikasi foreground adalah aplikasi media.
    if (hasMediaFlag(iv)) {
      var mediaApps = (rules && rules.mediaApps) || DEFAULT_MEDIA_APPS;
      for (var m = 0; m < mediaApps.length; m++) {
        if (app === lower(mediaApps[m])) {
          return { category: "media", label: labelOf(rules, "media"), reason: "flag-media" };
        }
      }
      // Flag media menyala tapi aplikasi depan bukan pemutar media (mis. musik
      // di latar sambil kerja di Word): interval itu dinilai dari aplikasinya.
    }
    // State Idle tanpa flag rapat/media -> Idle (apa pun aplikasinya/tab-nya).
    // Diletakkan SEBELUM aturan whitelist/domain/judul/aplikasi: state 1
    // berarti tanpa input >= 3 menit, jadi tab/aplikasi yang terbuka bukan
    // bukti pemakaian aktif. Contoh DESAIN 2.3: idle chrome YouTube 2384 dtk
    // tetap "Idle", bukan "Non-kerja" — baru jadi Media bila flag media ada.
    if (state === 1) {
      return { category: "idle", label: labelOf(rules, "idle"), reason: "state-idle" };
    }
    // 4) Whitelist pelatihan (v1 kosong -> tidak pernah cocok).
    if (whitelistHit(iv, rules)) {
      return { category: "pelatihan", label: labelOf(rules, "pelatihan"), reason: "whitelist-pelatihan" };
    }
    // 5) Aturan domain dari URL tab (butuh ekstensi browser).
    if (iv.url) {
      var host = hostOf(iv.url);
      var domains = (rules && rules.domainRules) || [];
      for (var d = 0; d < domains.length; d++) {
        if (domains[d] && domains[d].domain && domainMatches(host, domains[d].domain)) {
          return { category: domains[d].category, label: labelOf(rules, domains[d].category), reason: "domain:" + domains[d].domain };
        }
      }
    }
    // 6) Aturan judul — HANYA pola judul khas (SIPD, YouTube). Bukan jalan umum.
    var titles = (rules && rules.titleRules) || [];
    for (var t = 0; t < titles.length; t++) {
      if (titles[t] && titles[t].contains && lower(title).indexOf(lower(titles[t].contains)) !== -1) {
        return { category: titles[t].category, label: labelOf(rules, titles[t].category), reason: "judul:" + titles[t].contains };
      }
    }
    // State Idle sudah ditangani di atas (sebelum whitelist).
    // 7) Aturan aplikasi (exe, case-insensitive: WINWORD.EXE == winword.exe).
    var appMap = appRuleMap(rules);
    if (app && appMap[app]) {
      return { category: appMap[app], label: labelOf(rules, appMap[app]), reason: "app:" + app };
    }
    // 8) Tidak ada aturan yang cocok -> Belum dikategorikan (mencolok).
    return { category: unknown, label: labelOf(rules, unknown), reason: "tidak-ada-aturan" };
  }

  var WIB_MS = 7 * 3600 * 1000;
  function wibHourOf(ms) { return Math.floor(((ms + WIB_MS) / 3600000) % 24); }
  function nextWibHourBoundary(ms) {
    var shifted = ms + WIB_MS;
    return Math.floor(shifted / 3600000) * 3600000 + 3600000 - WIB_MS;
  }
  function addSplitHourly(perHour, iv, category, dur) {
    var start = new Date(iv.start).getTime(), end = new Date(iv.end).getTime();
    if (isNaN(start)) return;
    if (!(end > start) || !dur) {
      if (iv.start) perHour[wibHourOf(start)][category] = (perHour[wibHourOf(start)][category] || 0) + dur;
      return;
    }
    var t = start;
    while (t < end) {
      var segEnd = Math.min(end, nextWibHourBoundary(t));
      perHour[wibHourOf(t)][category] = (perHour[wibHourOf(t)][category] || 0) + Math.round((segEnd - t) / 1000);
      t = segEnd;
    }
  }

  /* Hitung metrik produktivitas dari sekumpulan interval (DESAIN 2.1–2.2).
     opts: { workMinutes } (default: rules.workHours.workMinutesPerDay atau
     480; untuk rentang multi-hari isi total menit jam kerja rentang itu),
     { date: "YYYY-MM-DD" } (opsional — bila diisi, tidakTerekam dihitung
     untuk hari itu: jam kerja 08:00–17:00 minus istirahat 12:00–13:00,
     dikurangi waktu terekam di dalam jendela itu; untuk hari ini jendela
     dipotong sampai sekarang, supaya jam kerja yang belum terjadi tidak
     dihitung "tidak terekam"; untuk tanggal di masa depan -> null).
     Mengembalikan detik per kategori + skor. Skor = (kerja + rapat +
     pelatihan) / workSeconds * 100. Bila TIDAK ADA interval sama sekali
     -> skor null ("—", bukan 0%). */
  function computeMetrics(intervals, rules, opts) {
    rules = rules || {};
    opts = opts || {};
    var list = Array.isArray(intervals) ? intervals : [];
    var workMinutes = opts.workMinutes != null ? opts.workMinutes
      : ((rules.workHours && rules.workHours.workMinutesPerDay) || 480);
    var workSeconds = Math.max(0, Math.round(workMinutes)) * 60;

    var seconds = {
      kerja: 0, rapat: 0, pelatihan: 0, media: 0,
      nonKerja: 0, netral: 0, "belum-dikategorikan": 0,
      idle: 0, terkunci: 0, tidur: 0, boot: 0, shutdown: 0
    };
    var perHour = [];
    for (var h = 0; h < 24; h++) perHour.push({});
    var perApp = {};
    var totalTerekam = 0;

    for (var i = 0; i < list.length; i++) {
      var iv = list[i];
      var dur = durOf(iv);
      var cat = categorize(iv, rules).category;
      var key = cat === "non-kerja" ? "nonKerja" : cat;
      if (!(key in seconds)) key = "belum-dikategorikan";
      seconds[key] += dur;
      totalTerekam += dur;
      addSplitHourly(perHour, iv, key, dur);
      var appName = (iv.app && String(iv.app)) || "—";
      if (!perApp[appName]) perApp[appName] = { total: 0 };
      perApp[appName].total += dur;
      perApp[appName][key] = (perApp[appName][key] || 0) + dur;
    }

    var numerator = seconds.kerja + seconds.rapat + seconds.pelatihan;
    var score = null;
    // H-D1: skor tidak boleh >100% — pembilang bisa melampaui penyebut bila
    // interval tumpang-tindih/lembur dijumlah mentah. Cap di 100.
    if (list.length > 0 && workSeconds > 0) score = Math.min(100, Math.round((numerator / workSeconds) * 100));
    var scoreTerekam = null;
    if (list.length > 0 && totalTerekam > 0) scoreTerekam = Math.round((numerator / totalTerekam) * 100);

    var tidakTerekam = null;
    if (opts.date && /^\d{4}-\d{2}-\d{2}$/.test(opts.date)) {
      var todayStr = new Intl.DateTimeFormat("en-CA", { timeZone: "Asia/Jakarta", year: "numeric", month: "2-digit", day: "2-digit" }).format(new Date());
      if (opts.date <= todayStr) {
        var segments = [
          [opts.date + "T08:00:00+07:00", opts.date + "T12:00:00+07:00"],
          [opts.date + "T13:00:00+07:00", opts.date + "T17:00:00+07:00"]
        ];
        var nowMs = Date.now();
        var recordedInWindow = 0;
        for (var s = 0; s < segments.length; s++) {
          var segStart = new Date(segments[s][0]).getTime();
          var segEnd = Math.min(new Date(segments[s][1]).getTime(), opts.date === todayStr ? nowMs : Infinity);
          if (segEnd <= segStart) continue;
          for (var j = 0; j < list.length; j++) {
            var ivStart = new Date(list[j].start).getTime();
            var ivEnd = new Date(list[j].end).getTime();
            if (!(ivEnd > ivStart)) continue;
            var overlap = Math.min(ivEnd, segEnd) - Math.max(ivStart, segStart);
            if (overlap > 0) recordedInWindow += Math.round(overlap / 1000);
          }
        }
        tidakTerekam = Math.max(0, workSeconds - recordedInWindow);
      }
    }

    return {
      intervals: list.length,
      seconds: seconds,
      totalTerekam: totalTerekam,
      tidakTerekam: tidakTerekam,
      workSeconds: workSeconds,
      score: score,
      scoreTerekam: scoreTerekam,
      perHour: perHour,
      perApp: perApp
    };
  }

  /* Penanda live "Bekerja / Non-produktif" .
     Dihitung dari SATU snapshot live (state + app + title dari GET /live)
     lewat categorize() yang sama — bukan dari interval yang sudah menutup.
       state 1 (Idle) / 3 (Terkunci) / 4 (Tidur) / 0 (Boot) / 5 (Shutdown)
         -> "Non-produktif", apa pun aplikasinya.
       state 2 (Aktif) -> petakan kategori: Kerja/Rapat/Pelatihan -> "Bekerja";
         Media/Non-kerja/Netral -> "Non-produktif";
         Belum dikategorikan -> "Belum dikategorikan" (label sendiri — JANGAN
         ditampilkan sebagai "Non-produktif", karena itu penilaian yang belum
         berdasar).
     Dipakai kartu SEKARANG + tabel PC di Dashboard utama (diperbarui tiap
     polling 2 detik). Bila tidak ada snapshot live sama sekali, pemanggil
     TIDAK memanggil fungsi ini — ia menampilkan "tidak live".
     PERHATIAN (ketegangan dengan DESAIN 2.1, dicatat untuk koordinator):
     untuk METRIK interval, rapat idle tetap dihitung Rapat bila flag rapat
     menyala. Untuk PENANDA LIVE ini, spesifikasi 13:52 menetapkan state
     yang menang — idle + flag rapat tetap "Non-produktif" di penanda live.
     Bila rapat idle perlu tampil "Bekerja" juga di live, urutan di
     fungsi ini harus dibalik (flag rapat diperiksa sebelum state).
     CATATAN: Rapat-live di sini hanya berasal dari flag meeting (ekstensi
     browser, belum ada). Penanda Rapat dari nama aplikasi saja (Zoom.exe /
     Teams sedang rapat) adalah jalan pintas sampai flag itu ada — dan saat
     ini TIDAK diterapkan: ms-teams.exe dihitung Kerja (chat), Zoom.exe tanpa
     flag Belum dikategorikan, karena nama aplikasi tidak bisa membedakan
     chat Teams dari rapat Teams. */
  function liveWorkStatus(snapshot, rules) {
    snapshot = snapshot || {};
    var state = normalizeState(snapshot.state);
    if (state === 1 || state === 3 || state === 4 || state === 0 || state === 5) {
      return "Non-produktif";
    }
    var cat = categorize(snapshot, rules).category;
    if (cat === "kerja" || cat === "rapat" || cat === "pelatihan") return "Bekerja";
    if (cat === "belum-dikategorikan") return "Belum dikategorikan";
    return "Non-produktif";
  }

  /* Nama tampilan client (alias) — SATU tempat, dipakai Dashboard (app.js)
     dan Laporan (laporan.js). display_name dari server bila ada (sudah
     di-trim server); bila tidak, hostname; bila tidak ada keduanya,
     client_id. Alias kosong / hanya spasi dianggap tidak ada — alias
     TIDAK PERNAH mengganti hostname asli, hanya menampilkannya. */
  /* Nama efektif PC (revisi layout final 2026-12-28, butir 7): PC tanpa
     nama tampil "PC belum bernama", bukan ID 8 karakter. Hostname sintetis
     (8 karakter pertama client_id, dipasang merge saat PC belum ditemukan
     discovery) dianggap TIDAK ADA nama — sama seperti tanpa hostname. */
  function displayNameOf(c) {
    if (!c) return "";
    var d = c.display_name;
    if (typeof d === "string" && d.trim() !== "") return d.trim();
    var h = c.hostname;
    var synthetic = typeof h === "string" && h !== "" &&
      typeof c.client_id === "string" && h === c.client_id.slice(0, 8);
    if (typeof h === "string" && h !== "" && !synthetic) return h;
    return "PC belum bernama";
  }

  var api = { categorize: categorize, computeMetrics: computeMetrics, liveWorkStatus: liveWorkStatus, effectiveName: displayNameOf, displayNameOf: displayNameOf, DEFAULT_LABELS: DEFAULT_LABELS };
  if (typeof module !== "undefined" && module.exports) module.exports = api;
  global.WorkPulseCategory = api;
})(typeof window !== "undefined" ? window : globalThis);
