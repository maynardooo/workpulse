/* WorkPulse — halaman Laporan Produktivitas , diterapkan dari
   prototipe laporan. Menggantikan tema lama.
   Data: GET /rules (cache 5 menit) + GET /clients +
   GET /clients/discovered + GET /clients/{id}/timeline?date=YYYY-MM-DD
   (seluruh hari bulan kalender berjalan, 1 s.d. hari ini, dan seluruh
   hari bulan lalu untuk kolom "Perubahan") + GET /clients/{id}/live
   (untuk status PC). Kategori + skor dihitung di sini oleh
   WorkPulseCategory (category.js) dari rules.json — TIDAK pernah
   ditebak, TIDAK pernah disimpan. Kontrak login: respons 401 ->
   redirect ke /login (apiFetch).
   Bulan = bulan kalender (bukan 30 hari bergulir); minggu = ISO
   Senin–Minggu; hari kerja = Senin–Jumat. Bar berlabel + persen
   tertulis (aturan 2, tanpa peta panas/kotak kalender). Judul jendela
   TIDAK tampil di ringkasan (aturan 5).
   Rumus skor (sama dengan Dashboard, category.js computeMetrics):
   skor = min(100, round((kerja + rapat + pelatihan) / detikJamKerja
   * 100)); detikJamKerja = workMinutesPerDay x jumlah hari kerja x
   jumlah PC terdaftar (H-D1); skor null ("—") bila tidak ada interval
   sama sekali.
   Polling 2 detik: load ringan hanya mengambil ulang timeline hari ini
   + /live; data bulan berjalan/bulan lalu diambil ulang hanya saat
   tanggal berubah. Bila polling gagal, data terakhir tetap tampil
   dengan banner kesalahan yang jelas (bukan data contoh). */
"use strict";

const TZ = "Asia/Jakarta";
const POLL_MS = 2000;
const LIVE_STALE_MS = 10 * 1000;
const IDLE_MIN_MS = 30 * 60 * 1000;
const ONLINE_WINDOW_MS = 180 * 1000;
const CAT = window.WorkPulseCategory;

const $ = (id) => document.getElementById(id);
const els = {
  lapMonth: $("lapMonth"),
  lapError: $("lapError"), lapErrorText: $("lapErrorText"), btnRetry: $("btnRetry"),
  kpiMonthScore: $("kpiMonthScore"), kpiMonthScoreSub: $("kpiMonthScoreSub"),
  kpiWorkdays: $("kpiWorkdays"), kpiWorkdaysSub: $("kpiWorkdaysSub"),
  kpiIdleAvg: $("kpiIdleAvg"), kpiIdleAvgSub: $("kpiIdleAvgSub"),
  kpiRegistered: $("kpiRegistered"), kpiRegisteredSub: $("kpiRegisteredSub"),
  weeklyRows: $("weeklyRows"), weeklySub: $("weeklySub"),
  dailyRows: $("dailyRows"), dailySub: $("dailySub"),
  lapPcBody: $("lapPcBody"), lapPcSub: $("lapPcSub"),
  menuBtn: $("menuBtn"), backdrop: $("backdrop"), sidebar: $("sidebar"),
  kpiMonthScoreLabel: $("kpiMonthScoreLabel"),
  rangeSelect: $("rangeSelect"), searchPc: $("searchPc"),
  chBody: $("chBody"), chAll: $("chAll"), chInfo: $("chInfo"), chMsg: $("chMsg"), chState: $("chState"),
  chEmpty: $("chEmpty"), chClear: $("chClear"), chPrint: $("chPrint"), chCsv: $("chCsv"),
  lapPcLimit: $("lapPcLimit"), lapPcLimitFilter: $("lapPcLimitFilter"),
};

let state = {
  rules: null, rulesAt: 0, clients: [], discovered: [], live: {},
  date: "", monthKey: "", rangeData: {}, prevRangeData: {},
  loading: false, pollFailed: false, lastOkAt: null,
  /* Panel "Pilihan tampilan dan unduhan" (prototipe laporan, Fase 2):
     range "month" (Bulan ini, bawaan) atau "7d" (7 hari); loadedRange =
     rentang yang datanya sedang dimuat (ganti rentang -> loadFull).
     search = teks filter nama PC pada tabel Daftar PC. */
  range: "month", loadedRange: "", search: "",
  dailySel: new Set(), dailySig: "", dailyRows: [],
};

/* ---------- waktu (WIB) ---------- */
function wibDate(d = new Date()) {
  return new Intl.DateTimeFormat("en-CA", { timeZone: TZ, year: "numeric", month: "2-digit", day: "2-digit" }).format(d);
}
function wibTime(iso) {
  return new Intl.DateTimeFormat("id-ID", { timeZone: TZ, hour: "2-digit", minute: "2-digit", hour12: false }).format(new Date(iso));
}
function fmtDur(sec) {
  sec = Math.max(0, Math.round(sec));
  if (sec < 60) return sec + " dtk";
  const m = Math.floor(sec / 60), h = Math.floor(m / 60);
  if (h === 0) return m + " mnt";
  return h + "j " + (m % 60) + "m";
}
function esc(s) {
  return String(s ?? "").replace(/[&<>\"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
}
/* Hari YYYY-MM-DD (WIB) -> Date tengah malam WIB. */
function dateOf(isoDate) {
  return new Date(isoDate + "T00:00:00+07:00");
}
function isWorkday(isoDate) {
  const dow = dateOf(isoDate).getDay();
  return dow >= 1 && dow <= 5;
}
function monthDaysOf(year, month) {
  // month 0-based; hari 1 s.d. hari ini bila bulan berjalan.
  const today = wibDate();
  const last = new Date(Date.UTC(year, month + 1, 0)).getUTCDate();
  const out = [];
  for (let d = 1; d <= last; d++) {
    const iso = year + "-" + String(month + 1).padStart(2, "0") + "-" + String(d).padStart(2, "0");
    if (iso > today) break;
    out.push(iso);
  }
  return out;
}
function prevMonthDays() {
  const now = new Date();
  const y = now.getFullYear(), m = now.getMonth();
  const py = m === 0 ? y - 1 : y, pm = m === 0 ? 11 : m - 1;
  const last = new Date(Date.UTC(py, pm + 1, 0)).getUTCDate();
  const out = [];
  for (let d = 1; d <= last; d++) {
    out.push(py + "-" + String(pm + 1).padStart(2, "0") + "-" + String(d).padStart(2, "0"));
  }
  return out;
}
/* n hari terakhir (hari ini + n-1 hari sebelumnya), urut menaik, WIB.
   WIB tanpa DST sehingga pengurangan 24 jam aman. */
function lastDays(n) {
  const out = [];
  for (let i = n - 1; i >= 0; i--) out.push(wibDate(new Date(Date.now() - i * 86400000)));
  return out;
}
/* Tanggal rentang terpilih ("month" = bulan kalender berjalan 1 s.d.
   hari ini; "7d" = 7 hari terakhir) + rentang pembandingnya
   ("month" = bulan lalu utuh; "7d" = 7 hari sebelum 7 hari ini).
   Pembanding dipakai kolom "Perubahan" + sub KPI. */
function rangeDays() {
  if (state.range === "7d") return lastDays(7);
  const now = new Date();
  return monthDaysOf(now.getFullYear(), now.getMonth());
}
function rangePrevDays() {
  if (state.range === "7d") {
    const out = [];
    for (let i = 13; i >= 7; i--) out.push(wibDate(new Date(Date.now() - i * 86400000)));
    return out;
  }
  return prevMonthDays();
}
/* Senin (ISO) dari suatu tanggal YYYY-MM-DD. */
function mondayOf(isoDate) {
  const d = dateOf(isoDate);
  const dow = (d.getDay() + 6) % 7; // Senin=0
  const mon = new Date(d.getTime() - dow * 86400000);
  return wibDate(mon);
}
const MONTH_LONG = new Intl.DateTimeFormat("id-ID", { timeZone: TZ, month: "long", year: "numeric" });
const MONTH_SHORT = new Intl.DateTimeFormat("id-ID", { timeZone: TZ, month: "short" });
function fmtDayShort(isoDate) {
  return String(dateOf(isoDate).getDate()) + " " + MONTH_SHORT.format(dateOf(isoDate)).replace(".", "");
}
function fmtDelta(d) {
  if (d === null || d === undefined) return "—";
  if (d === 0) return "0";
  return (d > 0 ? "+" : "−") + Math.abs(d);
}

/* ---------- fetch ---------- */
async function apiFetch(url, opts) {
  const options = Object.assign({ cache: "no-store" }, opts || {});
  const method = String(options.method || "GET").toUpperCase();
  if (method !== "GET" && method !== "HEAD" && window.WorkPulseCsrf) {
    const t = await window.WorkPulseCsrf.ensureToken();
    options.headers = Object.assign({}, options.headers, { "X-CSRF-Token": t });
  }
  const r = await fetch(url, options);
  if (r.status === 401) {
    try { location.href = "/login"; } catch (e) { /* lingkungan tanpa location */ }
    const err = new Error(url + " -> 401");
    err.status = 401;
    throw err;
  }
  if (r.status === 403) {
    if (window.WorkPulseCsrf) window.WorkPulseCsrf.clear();
    const err = new Error(window.WorkPulseCsrf
      ? window.WorkPulseCsrf.forbiddenMessage()
      : "Token keamanan (CSRF) tidak valid — silakan login ulang.");
    err.status = 403;
    throw err;
  }
  return r;
}
async function getJSON(path) {
  const r = await apiFetch(path);
  if (!r.ok) throw new Error(path + " -> " + r.status);
  return r.json();
}

/* ---------- load ---------- */
async function load() {
  if (state.loading) return;
  state.loading = true;
  try {
    /* loadFull bila tanggal berubah ATAU rentang berubah (pilih "7 hari"
       setelah "Bulan ini" harus mengambil ulang timeline rentang baru). */
    if (wibDate() !== state.date || state.range !== state.loadedRange) await loadFull();
    else await loadLight();
  } finally { state.loading = false; }
}
async function fetchTimelines(clients, dates) {
  const data = {};
  await Promise.all(clients.map(async (c) => {
    data[c.client_id] = {};
    await Promise.all(dates.map(async (date) => {
      try { data[c.client_id][date] = await getJSON("/clients/" + encodeURIComponent(c.client_id) + "/timeline?date=" + date); }
      catch (e) { data[c.client_id][date] = []; }
    }));
  }));
  return data;
}
async function loadFull() {
  if (window.WorkPulseCsrf) window.WorkPulseCsrf.ensureToken().catch(() => {});
  try {
    await getJSON("/health");
    if (!state.rules || Date.now() - state.rulesAt > 5 * 60 * 1000) {
      try { state.rules = await getJSON("/rules"); state.rulesAt = Date.now(); }
      catch (e) { state.rules = null; }
    }
    const [clients, discovered] = await Promise.all([getJSON("/clients"), getJSON("/clients/discovered")]);
    const days = rangeDays();
    const prevDays = rangePrevDays();
    const [rangeData, prevRangeData] = await Promise.all([
      fetchTimelines(clients, days),
      fetchTimelines(clients, prevDays),
    ]);
    const live = {};
    await Promise.all(clients.map(async (c) => {
      try { live[c.client_id] = await getJSON("/clients/" + encodeURIComponent(c.client_id) + "/live"); }
      catch (e) { /* tidak ada live state untuk client ini */ }
    }));
    state.clients = clients; state.discovered = discovered;
    state.rangeData = rangeData; state.prevRangeData = prevRangeData; state.live = live;
    state.date = wibDate();
    state.monthKey = state.date.slice(0, 7);
    state.loadedRange = state.range;
    state.lastOkAt = new Date();
    els.lapError.hidden = true;
    state.pollFailed = false;
  } catch (e) {
    if (e && e.status === 401) return;
    els.lapErrorText.textContent = "Gagal memuat laporan — menampilkan data terakhir.";
    els.lapError.hidden = false;
    state.pollFailed = true;
  }
  render();
}
async function loadLight() {
  try {
    await getJSON("/health");
    const today = wibDate();
    await Promise.all(state.clients.map(async (c) => {
      try {
        if (!state.rangeData[c.client_id]) state.rangeData[c.client_id] = {};
        state.rangeData[c.client_id][today] = await getJSON("/clients/" + encodeURIComponent(c.client_id) + "/timeline?date=" + today);
      } catch (e) { /* pertahankan data hari ini yang sudah ada */ }
    }));
    const live = {};
    await Promise.all(state.clients.map(async (c) => {
      try { live[c.client_id] = await getJSON("/clients/" + encodeURIComponent(c.client_id) + "/live"); }
      catch (e) { /* tidak ada live state untuk client ini */ }
    }));
    state.live = live;
    state.lastOkAt = new Date();
    els.lapError.hidden = true;
    state.pollFailed = false;
  } catch (e) {
    if (e && e.status === 401) return;
    els.lapErrorText.textContent = "Gagal memperbarui laporan — menampilkan data terakhir.";
    els.lapError.hidden = false;
    state.pollFailed = true;
  }
  render();
}

/* ---------- gabung + status ---------- */
function mergedClients() {
  const map = new Map();
  for (const d of state.discovered) {
    try {
      if (!d || d.client_id == null || d.client_id === "") { console.warn("Entri discovery dilewati: tanpa client_id", d); continue; }
      map.set(d.client_id, { ...d, seen_last: d.last_seen, last_seen: null, hasData: false });
    } catch (e) { console.warn("Entri discovery dilewati:", d && d.client_id, e); }
  }
  for (const c of state.clients) {
    try {
      if (!c || c.client_id == null || c.client_id === "") { console.warn("Entri client dilewati: tanpa client_id", c); continue; }
      const cur = map.get(c.client_id) || { client_id: c.client_id, hostname: c.client_id.slice(0, 8), lan_ip: "—", version: "—", enrolled: true };
      cur.last_seen = c.last_seen; cur.hasData = true; cur.status = c.status; cur.status_reason = c.status_reason;
      if (c.display_name != null) cur.display_name = c.display_name;
      map.set(c.client_id, cur);
    } catch (e) { console.warn("Entri client dilewati:", c && c.client_id, e); }
  }
  return [...map.values()];
}
function lastActivityMs(c) {
  const times = [c.last_seen, c.seen_last].filter(Boolean).map((t) => new Date(t).getTime());
  return times.length ? Math.max(...times) : 0;
}
function effName(c) {
  try {
    if (CAT && typeof CAT.effectiveName === "function") {
      const v = CAT.effectiveName(c);
      if (v) return String(v);
    }
  } catch (e) { /* fallback di bawah */ }
  if (!c) return "";
  if (typeof c.display_name === "string" && c.display_name.trim() !== "") return c.display_name.trim();
  /* Butir 7: hostname sintetis (8 karakter pertama client_id) bukan nama —
     PC tanpa nama tampil "PC belum bernama". (CAT.effectiveName di atas
     sudah menerapkan aturan yang sama; fallback ini untuk bila CAT gagal.) */
  var h = c.hostname;
  var synthetic = typeof h === "string" && h !== "" &&
    typeof c.client_id === "string" && h === c.client_id.slice(0, 8);
  if (typeof h === "string" && h !== "" && !synthetic) return h;
  return "PC belum bernama";
}
function hasAlias(c) {
  return !!c && typeof c.display_name === "string" && c.display_name.trim() !== "" &&
    c.display_name.trim() !== (c.hostname || "");
}
function isLiveFresh(l) {
  return !!l && !!l.updated_at && Date.now() - new Date(l.updated_at).getTime() < LIVE_STALE_MS;
}
/* Status tiga arah (aturan 4) — sama seperti Dashboard (app.js):
   idle dihitung setelah 30 menit tanpa input; tanpa snapshot live segar,
   dipakai interval terakhir hari ini + kesegaran aktivitas 3 menit. */
function pcStatusOf(c) {
  if (!c.enrolled) return { key: "not_enrolled", label: "Belum terdaftar", dot: "mati", sinceMs: 0 };
  const l = state.live[c.client_id];
  if (isLiveFresh(l)) {
    const st = Number(l.state);
    const sinceMs = l.since ? new Date(l.since).getTime() : 0;
    if (st === 2) return { key: "active", label: "Aktif", dot: "aktif", sinceMs };
    if (st === 1) {
      const elapsed = sinceMs ? Date.now() - sinceMs : 0;
      if (elapsed > IDLE_MIN_MS) return { key: "idle", label: "Tidak aktif", dot: "idle", sinceMs };
      return { key: "active", label: "Aktif", dot: "aktif", sinceMs };
    }
    return { key: "off", label: "Mati/terkunci", dot: "mati", sinceMs };
  }
  const lastAct = lastActivityMs(c);
  if (!lastAct || Date.now() - lastAct >= ONLINE_WINDOW_MS) {
    return { key: "off", label: "Mati/terkunci", dot: "mati", sinceMs: lastAct };
  }
  const today = state.date;
  const tl = (state.rangeData[c.client_id] && state.rangeData[c.client_id][today]) || [];
  if (tl.length) {
    const last = tl.slice().sort((a, b) => new Date(a.end || a.start) - new Date(b.end || b.start)).pop();
    const st = Number(last.state);
    const sinceMs = new Date(last.end || last.start).getTime();
    if (st === 2) return { key: "active", label: "Aktif", dot: "aktif", sinceMs };
    if (st === 1) return { key: "idle", label: "Tidak aktif", dot: "idle", sinceMs };
    return { key: "off", label: "Mati/terkunci", dot: "mati", sinceMs };
  }
  return { key: "off", label: "Mati/terkunci", dot: "mati", sinceMs: lastAct };
}
function statusCell(s) {
  return '<span class="status-line"><span class="dot ' + s.dot + '" aria-hidden="true"></span><span class="st">' + esc(s.label) + "</span></span>";
}
/* Interval dari kumpulan data {clientId: {date: [...]}} untuk tanggal
   tertentu (semua PC) atau satu PC (semua tanggal dalam kumpulan itu). */
function intervalsFor(data, dates, clientId) {
  const out = [];
  const ids = clientId ? [clientId] : Object.keys(data);
  for (const id of ids) {
    const perDate = data[id] || {};
    for (const d of dates) {
      const list = perDate[d] || [];
      for (const r of list) out.push({ ...r, client_id: id });
    }
  }
  return out;
}
function scoreFor(intervals, workMinutes) {
  if (!CAT || !state.rules) return null;
  return CAT.computeMetrics(intervals, state.rules, { workMinutes }).score;
}
function topAppOf(intervals) {
  const appDur = {};
  for (const r of intervals) {
    if (r.state === 2 && r.app) appDur[r.app] = (appDur[r.app] || 0) + (r.dur || 0);
  }
  const top = Object.entries(appDur).sort((a, b) => b[1] - a[1])[0];
  return top ? top[0] : "—";
}

/* ---------- render ---------- */
function render() {
  const clients = mergedClients();
  const enrolled = clients.filter((c) => c.enrolled);
  const pcs = Math.max(1, enrolled.length);
  const perDay = (state.rules && state.rules.workHours && state.rules.workHours.workMinutesPerDay) || 480;
  const days = rangeDays();
  const prevDays = rangePrevDays();
  const workdays = days.filter(isWorkday);
  const prevWorkdays = prevDays.filter(isWorkday);
  /* Label rentang (dipakai semua sub/judul di bawah): "bulan ini" /
     "7 hari terakhir", pembanding "bulan lalu" / "7 hari sebelumnya". */
  const is7d = state.range === "7d";
  const rangeName = is7d ? "7 hari terakhir" : "bulan ini";
  const prevMonthName = prevDays.length ? MONTH_LONG.format(dateOf(prevDays[0])).split(" ")[0] : "";
  const prevName = is7d ? "7 hari sebelumnya" : prevMonthName;

  /* Judul rentang — tanggal LIVE (bukan hardcode): berubah otomatis
     tiap ganti bulan. "Desember 2026 · 1–28 Des" (Bulan ini);
     "Desember 2026 · 22–28 Des" (7 hari; bila dua bulan,
     "Desember 2026 · 27 Nov–3 Des"). */
  const firstDay = days[0], lastDay = days[days.length - 1];
  if (!firstDay) {
    els.lapMonth.textContent = "—";
  } else if (firstDay.slice(0, 7) === lastDay.slice(0, 7)) {
    els.lapMonth.textContent = MONTH_LONG.format(dateOf(lastDay)) + " · " + dateOf(firstDay).getDate() + "–" + dateOf(lastDay).getDate() + " " + MONTH_SHORT.format(dateOf(lastDay)).replace(".", "");
  } else {
    els.lapMonth.textContent = MONTH_LONG.format(dateOf(lastDay)) + " · " + fmtDayShort(firstDay) + "–" + fmtDayShort(lastDay);
  }

  const rangeRows = intervalsFor(state.rangeData, days);
  const prevRows = intervalsFor(state.prevRangeData, prevDays);
  const rangeScore = scoreFor(rangeRows, perDay * Math.max(1, workdays.length) * pcs);
  const prevScore = scoreFor(prevRows, perDay * Math.max(1, prevWorkdays.length) * pcs);

  // --- KPI.
  if (els.kpiMonthScoreLabel) els.kpiMonthScoreLabel.textContent = is7d ? "Produktivitas 7 hari terakhir" : "Produktivitas bulan ini";
  els.kpiMonthScore.textContent = rangeScore === null ? "—" : rangeScore + "%";
  if (rangeScore === null || prevScore === null) {
    els.kpiMonthScoreSub.textContent = rangeScore === null ? "belum ada data " + rangeName : prevName + " tidak ada data";
  } else {
    els.kpiMonthScoreSub.textContent = fmtDelta(rangeScore - prevScore) + " poin dari " + prevName;
  }
  const daysWithData = workdays.filter((d) => intervalsFor(state.rangeData, [d]).length > 0).length;
  els.kpiWorkdays.textContent = daysWithData + "/" + workdays.length;
  els.kpiWorkdaysSub.textContent = workdays.length + " hari kerja " + (is7d ? "dalam 7 hari" : "di bulan ini");
  let idleSec = 0;
  for (const r of rangeRows) if (Number(r.state) === 1) idleSec += (r.dur || 0);
  els.kpiIdleAvg.textContent = rangeRows.length === 0 ? "—" : fmtDur(idleSec / (pcs * Math.max(1, workdays.length)));
  els.kpiIdleAvgSub.textContent = "per PC per hari";
  els.kpiRegistered.textContent = String(enrolled.length);
  const activeInRange = enrolled.filter((c) => intervalsFor(state.rangeData, days, c.client_id).length > 0).length;
  els.kpiRegisteredSub.textContent = activeInRange + " aktif " + rangeName;

  // --- Produktif per minggu (ISO Senin–Minggu).
  const weeks = [];
  for (const d of days) {
    const mon = mondayOf(d);
    let w = weeks.find((x) => x.mon === mon);
    if (!w) { w = { mon, days: [] }; weeks.push(w); }
    w.days.push(d);
  }
  els.weeklySub.textContent = weeks.length ? weeks.length + " minggu " + (is7d ? "dalam 7 hari" : "di bulan ini") : "—";
  /* Puncak mingguan = skor tertinggi . Dihitung dulu supaya kelas
     .hot bisa dipasang saat render; seri (skor sama) ikut ember semua. */
  const weekScores = weeks.map((w) => {
    const wWorkdays = w.days.filter(isWorkday);
    return scoreFor(intervalsFor(state.rangeData, w.days), perDay * Math.max(1, wWorkdays.length) * pcs);
  });
  const weekValid = weekScores.filter((s) => s !== null);
  const weekPeak = weekValid.length ? Math.max(...weekValid) : null;
  els.weeklyRows.innerHTML = weeks.length ? weeks.map((w, i) => {
    const sc = weekScores[i];
    const isCurrent = w.days.includes(state.date);
    const range = fmtDayShort(w.days[0]) + "–" + fmtDayShort(w.days[w.days.length - 1]);
    const label = (isCurrent ? "Minggu ini" : "Minggu " + (i + 1)) + " · " + range;
    const val = sc === null ? "—" : sc + "%";
    const hot = sc !== null && sc === weekPeak ? ' class="hot"' : "";
    /* Butir 1: kelas week-row supaya pemadatan final-fix (4px) berlaku. */
    return '<div class="rowlab week-row"><span class="lbl">' + esc(label) + '</span><span class="val">' + val + "</span></div>" +
      '<div class="bar"><i' + hot + ' style="width:' + (sc === null ? 0 : sc) + '%"></i></div>';
  }).join("") : '<div class="empty">Belum ada data ' + rangeName + '.</div>';

  // --- Produktif per hari kerja (rata-rata skor harian per hari kerja).
  const weekdayNames = ["Senin", "Selasa", "Rabu", "Kamis", "Jumat"];
  els.dailySub.textContent = "Rata-rata produktivitas per hari kerja";
  const dayAvgs = weekdayNames.map((name, idx) => {
    const dow = idx + 1; // Senin=1 .. Jumat=5
    const dayScores = days
      .filter((d) => dateOf(d).getDay() === dow)
      .map((d) => scoreFor(intervalsFor(state.rangeData, [d]), perDay * pcs))
      .filter((s) => s !== null);
    return dayScores.length ? Math.round(dayScores.reduce((a, b) => a + b, 0) / dayScores.length) : null;
  });
  const dayValid = dayAvgs.filter((s) => s !== null);
  const dayPeak = dayValid.length ? Math.max(...dayValid) : null;
  els.dailyRows.innerHTML = weekdayNames.map((name, idx) => {
    const avg = dayAvgs[idx];
    const val = avg === null ? "—" : avg + "%";
    const hot = avg !== null && avg === dayPeak ? ' class="hot"' : "";
    /* Butir 1: kelas day-row supaya pemadatan final-fix (4px) berlaku. */
    return '<div class="rowlab day-row"><span class="lbl">' + name + '</span><span class="val">' + val + "</span></div>" +
      '<div class="bar"><i' + hot + ' style="width:' + (avg === null ? 0 : avg) + '%"></i></div>';
  }).join("");

  // --- Daftar PC (skor rentang ini + perubahan vs rentang pembanding).
  /* Filter "Cari PC": hanya memengaruhi tabel Daftar PC
     (pencocokan sebagian, tidak peka huruf besar/kecil, pada nama efektif
     atau ID klien); KPI + panel mingguan/harian tetap laporan seluruh PC.
     Kosong = tampil semua. */
  const q = state.search.trim().toLowerCase();
  const shown = enrolled
    .filter((c) => !q || effName(c).toLowerCase().includes(q) || String(c.client_id || "").toLowerCase().includes(q))
    .sort((a, b) => effName(a).localeCompare(effName(b), "id-ID"));
  els.lapPcSub.textContent = enrolled.length + " PC · produktivitas " + rangeName + (q ? " · pencarian: \"" + state.search.trim() + "\"" : "");
  els.lapPcBody.innerHTML = shown.length ? shown.map((c) => {
    const s = pcStatusOf(c);
    const mine = intervalsFor(state.rangeData, days, c.client_id);
    const minePrev = intervalsFor(state.prevRangeData, prevDays, c.client_id);
    const sc = scoreFor(mine, perDay * Math.max(1, workdays.length));
    const scPrev = scoreFor(minePrev, perDay * Math.max(1, prevWorkdays.length));
    const delta = (sc === null || scPrev === null) ? null : sc - scPrev;
    /* Sub-baris nama PC : prefix ID 8 karakter
       (hostname sintetis) DIHILANGKAN; hostname asli tetap tampil di
       desktop bila PC diganti nama. Tabel HP Laporan tidak punya sub-baris
       (prototipe HP: PC/Status/Produktif saja). Nama PC menaut ke halaman
       Detail PC (Fase 2). */
    const isSyntheticHost = (c.hostname || "") === (c.client_id || "").slice(0, 8);
    const nameSub = hasAlias(c) && !isSyntheticHost ? '<div class="sub2 pc-sub-desktop">' + esc(c.hostname) + "</div>" : "";
    return '<tr><td><a class="pc-link" href="/detail-pc.html?id=' + encodeURIComponent(c.client_id) + '"><b>' + esc(effName(c)) + "</b></a>" + nameSub + "</td>" +
      "<td>" + statusCell(s) + "</td>" +
      '<td class="col-app">' + esc(topAppOf(mine)) + "</td>" +
      '<td class="num">' + (sc === null ? "—" : sc + "%") + "</td>" +
      '<td class="num col-delta">' + fmtDelta(delta) + "</td></tr>";
  }).join("") : (q
    ? '<tr><td colspan="5"><div class="empty">Tidak ada PC yang cocok dengan "' + esc(state.search.trim()) + '".</div></td></tr>'
    : '<tr><td colspan="5"><div class="empty">Belum ada data ' + rangeName + '. PC akan muncul setelah agen pertama kali melapor.</div></td></tr>');

  renderDaily(days, shown, perDay);
}


/* ---------- Daftar harian ----------
   Agregat per hari dihitung dari timeline per PC per hari yang sudah
   diambil laporan ini (GET /clients/{id}/timeline?date=...); backend
   belum punya endpoint agregat harian. PC yang dihitung = PC terdaftar
   yang sesuai pencarian. Hari tanpa interval tampil jujur
   "Tidak ada data", produktivitas "—". Urutan terbaru di atas supaya
   pilihan Tampilkan 5/10/20/Semua menampilkan hari terdekat. */
const WEEKDAY_LONG = new Intl.DateTimeFormat("id-ID", { timeZone: TZ, weekday: "long" });
const DATE_LONG = new Intl.DateTimeFormat("id-ID", { timeZone: TZ, day: "numeric", month: "short", year: "numeric" });
function dailyLimit() {
  const v = parseInt((els.lapPcLimitFilter && els.lapPcLimitFilter.value) ||
    (els.lapPcLimit && els.lapPcLimit.value) || "10", 10);
  return Number.isFinite(v) ? v : 10;
}
/* Status "Banyak tidak aktif" (keputusan 2026-12-30): total waktu tidak
   aktif per hari melewati 2 jam ATAU melewati 30% waktu tercatat, mana
   yang tercapai lebih dulu. Waktu tercatat = waktu aktif + waktu tidak
   aktif, sama dengan dua kolom yang tampil di Daftar harian. */
function dailyStatus(isToday, hasData, activeSec, idleSec) {
  if (!hasData) return { label: "Tidak ada data", cls: " none" };
  const recordedSec = activeSec + idleSec;
  if (idleSec > 2 * 60 * 60 || (recordedSec > 0 && idleSec > recordedSec * 0.30))
    return { label: "Banyak tidak aktif", cls: " idle" };
  return isToday ? { label: "Hari ini", cls: "" } : { label: "Aktif", cls: "" };
}
/* Interval timeline dipilih backend berdasarkan waktu MULAI pada tanggal
   yang diminta, sedangkan durasinya bisa melewati tengah malam. Karena itu
   agregat harian tidak boleh menjumlahkan dur mentah: setiap interval
   dipotong tepat pada batas hari WIB, termasuk potongan interval yang
   mulai pada hari sebelumnya (diambil dari data rentang + rentang
   pembanding yang sudah dimuat). Tumpang tindih pada PC yang sama juga
   dibuang, sehingga total tercatat per PC per hari tidak melewati 24 jam.
   Bila beberapa PC ditampilkan, totalnya adalah gabungan PC tersebut. */
function dailyCandidates(ids) {
  const seen = new Set();
  const out = [];
  for (const id of ids) {
    for (const source of [state.rangeData, state.prevRangeData]) {
      const perDate = (source && source[id]) || {};
      for (const list of Object.values(perDate)) {
        for (const r of list || []) {
          const key = [id, r.start || "", r.end || "", r.state, r.app || "", r.title || ""].join("\u0000");
          if (seen.has(key)) continue;
          seen.add(key);
          const start = new Date(r.start).getTime();
          let end = new Date(r.end).getTime();
          if (!Number.isFinite(start)) continue;
          if (!Number.isFinite(end) || end <= start) {
            const dur = Number(r.dur);
            if (!Number.isFinite(dur) || dur <= 0) continue;
            end = start + dur * 1000;
          }
          out.push({ ...r, client_id: id, _start: start, _end: end });
        }
      }
    }
  }
  return out;
}
function dailyClippedRows(candidates, date) {
  const dayStart = dateOf(date).getTime();
  const dayEnd = Math.min(dayStart + 86400000, Date.now());
  if (!(dayEnd > dayStart)) return [];
  const clipped = [];
  for (const r of candidates) {
    const a = Math.max(r._start, dayStart);
    const b = Math.min(r._end, dayEnd);
    if (!(b > a)) continue;
    clipped.push({ ...r,
      start: new Date(a).toISOString(), end: new Date(b).toISOString(),
      dur: Math.round((b - a) / 1000), _a: a, _b: b });
  }
  /* Satu PC hanya punya satu keadaan pada satu waktu. Potongan yang sudah
     tercakup interval sebelumnya tidak dihitung lagi; ini juga membuang
     duplikat dan tumpang tindih aktif/tidak aktif. */
  clipped.sort((x, y) => x.client_id.localeCompare(y.client_id) || x._a - y._a || y._b - x._b);
  const kept = [];
  const coveredByClient = new Map();
  for (const r of clipped) {
    let parts = [[r._a, r._b]];
    for (const [ca, cb] of coveredByClient.get(r.client_id) || []) {
      const next = [];
      for (const [a, b] of parts) {
        if (cb <= a || ca >= b) { next.push([a, b]); continue; }
        if (ca > a) next.push([a, Math.min(ca, b)]);
        if (cb < b) next.push([Math.max(cb, a), b]);
      }
      parts = next;
      if (!parts.length) break;
    }
    const covered = coveredByClient.get(r.client_id) || [];
    for (const [a, b] of parts) {
      if (b - a < 500) continue;
      kept.push({ ...r, start: new Date(a).toISOString(),
        end: new Date(b).toISOString(), dur: Math.round((b - a) / 1000) });
      covered.push([a, b]);
    }
    coveredByClient.set(r.client_id, covered);
  }
  for (const r of kept) { delete r._a; delete r._b; delete r._start; delete r._end; }
  return kept;
}
function renderDaily(days, pcsShown, perDay) {
  if (!els.chBody) return;
  const ids = pcsShown.map((c) => c.client_id);
  const candidates = dailyCandidates(ids);
  const allRows = days.slice().reverse().map((date) => {
    const rows = dailyClippedRows(candidates, date);
    let activeSec = 0, idleSec = 0;
    for (const r of rows) {
      if (Number(r.state) === 2) activeSec += (r.dur || 0);
      else if (Number(r.state) === 1) idleSec += (r.dur || 0);
    }
    const score = rows.length ? scoreFor(rows, perDay * Math.max(1, ids.length)) : null;
    const st = dailyStatus(date === state.date, rows.length > 0, activeSec, idleSec);
    return { date, label: DATE_LONG.format(dateOf(date)).replace(".", ""),
      weekday: WEEKDAY_LONG.format(dateOf(date)), activeSec, idleSec, score,
      topApp: rows.length ? topAppOf(rows) : "—", status: st.label,
      statusCls: st.cls, hasData: rows.length > 0 };
  });
  state.dailyRows = allRows;
  // Pilihan di luar rentang tampil dibuang supaya CSV/cetak tidak basi.
  const inRange = new Set(allRows.map((r) => r.date));
  for (const d of [...state.dailySel]) if (!inRange.has(d)) state.dailySel.delete(d);
  const limit = dailyLimit();
  const shownRows = limit > 0 ? allRows.slice(0, limit) : allRows;
  const sig = JSON.stringify([shownRows, [...state.dailySel].sort(), ids.length, state.range]);
  if (sig === state.dailySig) { syncDailyBar(shownRows); return; }
  state.dailySig = sig;
  els.chBody.innerHTML = shownRows.map((r) => {
    const sel = state.dailySel.has(r.date);
    const prod = r.score === null
      ? '<span class="prod-pct prod-empty">—</span>'
      : '<span class="prod-pct">' + r.score + '%</span><span class="prod-bar" role="img" aria-label="Produktivitas ' +
        r.score + ' persen"><i style="width:' + r.score + '%"></i></span>';
    return '<tr data-date="' + r.date + '"' + (sel ? ' class="sel"' : "") + '>' +
      '<td><input class="ch-check ch-row" type="checkbox" data-date="' + r.date + '"' +
      (sel ? " checked" : "") + ' aria-label="Pilih ' + esc(r.weekday) + " " + esc(r.label) + '"></td>' +
      "<td><b>" + esc(r.label) + '</b><span class="ch-day">' + esc(r.weekday) + "</span></td>" +
      "<td>" + (r.hasData ? fmtDur(r.activeSec) : "—") + "</td>" +
      '<td class="prod">' + prod + "</td>" +
      '<td class="idle-col">' + (r.hasData ? fmtDur(r.idleSec) : "—") + "</td>" +
      "<td>" + esc(r.topApp) + "</td>" +
      '<td><span class="st-badge' + r.statusCls + '"><i></i>' + esc(r.status) + "</span></td></tr>";
  }).join("");
  if (els.chEmpty) els.chEmpty.hidden = shownRows.length > 0;
  syncDailyBar(shownRows);
}
function pickedDaily() {
  return state.dailyRows.filter((r) => state.dailySel.has(r.date))
    .sort((a, b) => a.date.localeCompare(b.date));
}
function syncDailyBar(shownRows) {
  const p = pickedDaily();
  const vis = shownRows || [];
  // Baris status filter (satu kartu, 2026-12-31): status aktif selalu terbaca.
  if (els.chState) {
    const per = state.range === "7d" ? "7 hari terakhir" : "Bulan ini";
    const q = (state.search || "").trim();
    els.chState.innerHTML = "Menampilkan <b>" + vis.length + " hari</b> · " + per +
      (q ? " · pencarian “" + esc(q) + "”" : "");
  }
  const visSel = vis.filter((r) => state.dailySel.has(r.date)).length;
  if (els.chAll) {
    els.chAll.checked = vis.length > 0 && visSel === vis.length;
    els.chAll.indeterminate = visSel > 0 && visSel < vis.length;
  }
  for (const b of [els.chClear, els.chPrint, els.chCsv]) if (b) b.disabled = p.length === 0;
  if (els.chPrint) els.chPrint.textContent = p.length ? "Cetak (" + p.length + " hari)" : "Cetak";
  if (els.chCsv) els.chCsv.textContent = p.length ? "Unduh CSV (" + p.length + " hari)" : "Unduh CSV";
  if (els.chInfo) els.chInfo.innerHTML = p.length
    ? "<b>" + p.length + " hari dipilih</b><br>Yang diunduh atau dicetak: " + p.length +
      " hari terpilih (" + esc(p[0].label) + " – " + esc(p[p.length - 1].label) + ")."
    : "<b>Belum ada hari dipilih</b><br>Pilih minimal satu hari untuk mengunduh atau mencetak.";
}

/* ---------- Pilihan tampilan dan unduhan (prototipe laporan) ----------
   Unduh CSV: dibuat di sisi klien dari interval rentang terpilih (semua
   PC), kolom SAMA seperti /admin/export.csv
   (client_id,start,end,dur_seconds,state,app,title) — TIDAK tercatat di
   audit (berbeda dari /admin/export.csv yang tercatat "mengunduh data
   CSV"). Nama berkas workpulse-laporan-{bulan-ini|7-hari}-YYYY-MM-DD.csv.
   Cetak: catat dulu lewat POST /admin/record-print (audit "mencetak
   laporan", pola settings.js/detail-pc.js), window.print() HANYA bila
   pencatatan berhasil. */
async function recordCsv(kind, name) {
  try {
    const r = await apiFetch("/admin/record-csv", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ type: kind, name: name || "" }) });
    if (!r.ok) throw new Error("/admin/record-csv -> " + r.status);
  } catch (e) {
    if (els.chMsg) els.chMsg.textContent = "Pencatatan unduhan CSV gagal (data tetap diunduh): " + e.message;
  }
}
function neutralizeFormula(v) {
  const s = String(v ?? "");
  const t = s.replace(/^[ \t]+/, "");
  if (t.length === 0) return s;
  const c = t[0];
  if (c === "=" || c === "+" || c === "-" || c === "@" || c === "|" || c === "\t" || c === "\r")
    return "'" + s;
  return s;
}
function laporanCsvCell(v) {
  const s = neutralizeFormula(v === null || v === undefined ? "" : String(v));
  return /[",\r\n]/.test(s) ? '"' + s.replace(/"/g, '""') + '"' : s;
}
/* Unduh CSV Daftar harian: hanya hari terpilih, ringkasan per hari
   (tanpa judul jendela). Dicatat di audit lewat /admin/record-csv. */
function downloadCsv() {
  const p = pickedDaily();
  if (!p.length) return;
  const head = "Tanggal,Hari,Waktu aktif (menit),Produktivitas (%),Waktu tidak aktif (menit),Aplikasi paling sering dipakai,Status";
  const lines = p.map((r) => [r.date, r.weekday, Math.round(r.activeSec / 60),
    r.score === null ? "" : r.score, Math.round(r.idleSec / 60), r.topApp, r.status]
    .map(laporanCsvCell).join(","));
  const blob = new Blob(["\ufeff" + [head].concat(lines).join("\r\n")], { type: "text/csv;charset=utf-8" });
  const a = document.createElement("a");
  a.href = URL.createObjectURL(blob);
  a.download = "laporan-harian_" + p[0].date + "_" + p[p.length - 1].date + ".csv";
  void recordCsv("laporan", "daftar harian " + p.length + " hari");
  document.body.appendChild(a);
  a.click();
  a.remove();
  setTimeout(() => URL.revokeObjectURL(a.href), 1000);
  if (els.chMsg) els.chMsg.textContent = "Berhasil diunduh: " + a.download + " — " + p.length + " hari.";
}
async function printReport() {
  const p = pickedDaily();
  if (!p.length) return;
  if (els.chMsg) els.chMsg.textContent = "Mencatat pencetakan…";
  try {
    const r = await apiFetch("/admin/record-print", { method: "POST", headers: { "Content-Type": "application/json" }, body: "{}" });
    if (!r.ok) throw new Error("/admin/record-print -> " + r.status);
  } catch (e) {
    if (els.chMsg) els.chMsg.textContent = "Gagal mencatat pencetakan — laporan tidak dicetak.";
    return;
  }
  if (els.chMsg) els.chMsg.textContent = "";
  document.body.classList.add("print-daily");
  const done = () => document.body.classList.remove("print-daily");
  window.addEventListener("afterprint", done, { once: true });
  window.print();
  setTimeout(done, 1000);
}
if (els.rangeSelect) els.rangeSelect.addEventListener("change", () => {
  state.range = els.rangeSelect.value === "7d" ? "7d" : "month";
  state.dailySel.clear(); state.dailySig = "";
  load();
});
if (els.searchPc) els.searchPc.addEventListener("input", () => {
  state.search = els.searchPc.value || "";
  state.dailySel.clear(); state.dailySig = "";
  render();
});
for (const sel of [els.lapPcLimit, els.lapPcLimitFilter]) {
  if (sel) sel.addEventListener("change", () => { state.dailySig = ""; render(); });
}
if (els.chBody) els.chBody.addEventListener("change", (e) => {
  const c = e.target.closest(".ch-row");
  if (!c) return;
  if (c.checked) state.dailySel.add(c.dataset.date); else state.dailySel.delete(c.dataset.date);
  state.dailySig = "";
  render();
});
if (els.chAll) els.chAll.addEventListener("change", () => {
  const limit = dailyLimit();
  const vis = limit > 0 ? state.dailyRows.slice(0, limit) : state.dailyRows;
  for (const r of vis) {
    if (els.chAll.checked) state.dailySel.add(r.date); else state.dailySel.delete(r.date);
  }
  state.dailySig = "";
  render();
});
if (els.chClear) els.chClear.addEventListener("click", () => {
  state.dailySel.clear(); state.dailySig = "";
  if (els.chMsg) els.chMsg.textContent = "";
  render();
});
if (els.chCsv) els.chCsv.addEventListener("click", downloadCsv);
if (els.chPrint) els.chPrint.addEventListener("click", printReport);

/* ---------- drawer sidebar di HP + tombol Keluar ---------- */
function closeDrawer() {
  els.sidebar.classList.remove("open");
  els.backdrop.classList.remove("show");
  els.menuBtn.setAttribute("aria-expanded", "false");
}
els.menuBtn.addEventListener("click", () => {
  const open = !els.sidebar.classList.contains("open");
  els.sidebar.classList.toggle("open", open);
  els.backdrop.classList.toggle("show", open);
  els.menuBtn.setAttribute("aria-expanded", String(open));
});
els.backdrop.addEventListener("click", closeDrawer);
const btnLogout = $("btnLogout");
if (btnLogout && window.WorkPulseCsrf) btnLogout.addEventListener("click", () => window.WorkPulseCsrf.logout());

els.btnRetry.addEventListener("click", () => { load(); });

load();
setInterval(() => {
  if (typeof window.wpPollVisible === "function" && !window.wpPollVisible()) return;
  load();
}, POLL_MS);
