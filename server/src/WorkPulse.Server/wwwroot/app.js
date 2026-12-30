/* WorkPulse Dashboard — tema Banua Wuhu , diterapkan dari prototipe login
   (bagian .dash). Menggantikan tema lama.
   Data: GET /health, /rules (cache 5 menit), /clients,
   /clients/discovered, /clients/{id}/timeline?date=YYYY-MM-DD (hari ini
   + kemarin, untuk delta skor), /clients/{id}/live. Polling 2 detik.
   Kategori + skor dihitung di sini oleh WorkPulseCategory (category.js)
   dari rules.json — TIDAK pernah ditebak, TIDAK pernah disimpan.
   Kontrak login: respons 401 -> redirect ke /login (apiFetch).
   Tanpa ApexCharts: bar produktif per jam digambar sebagai div .bars
   berlabel (aturan 2, tanpa peta panas). Judul jendela TIDAK tampil di
   ringkasan (aturan 5) — feed menampilkan aplikasi + status + waktu.
   Status tiga arah (aturan 4): Aktif (lingkaran), Idle (kotak),
   Mati/terkunci (cincin); PC yang ditemukan tapi belum terdaftar tampil
   "Belum terdaftar". Idle dihitung setelah 30 menit tanpa input
   (snapshot live segar: state 1 + sejak > 30 menit; PC yang baru
   sebentar idle masih dihitung Aktif). Tanpa snapshot live segar,
   dipakai interval terakhir hari ini + kesegaran aktivitas 3 menit.
   Skor hari ini = rumus Laporan (H-D1): min(100, round((kerja + rapat
   + pelatihan) / (480 menit x jumlah PC terdaftar) * 100)); null ("—")
   bila tidak ada interval sama sekali. */
"use strict";

const TZ = "Asia/Jakarta";
const POLL_MS = 2000;
/* Live state basi bila updated_at lebih tua dari 10 detik (interval kirim
   normal 2 detik; 10 detik = 5x lipat, toleransi jeda jaringan). */
const LIVE_STALE_MS = 10 * 1000;
/* Idle dihitung setelah 30 menit tanpa input (sub KPI prototipe). */
const IDLE_MIN_MS = 30 * 60 * 1000;
/* Aktivitas dianggap segar bila upload/discovery dalam 3 menit terakhir. */
const ONLINE_WINDOW_MS = 180 * 1000;
const CAT = window.WorkPulseCategory;

const $ = (id) => document.getElementById(id);
const els = {
  dashDate: $("dashDate"),
  mockBanner: $("mockBanner"), btnRetry: $("btnRetry"),
  kpiScore: $("kpiScore"), kpiScoreSub: $("kpiScoreSub"),
  kpiActive: $("kpiActive"), kpiActiveSub: $("kpiActiveSub"),
  kpiIdle: $("kpiIdle"), kpiIdleSub: $("kpiIdleSub"),
  kpiOff: $("kpiOff"), kpiOffSub: $("kpiOffSub"),
  hourlyBars: $("hourlyBars"), hourlyHours: $("hourlyHours"), hourlySub: $("hourlySub"), hourlyPct: $("hourlyPct"),
  feedList: $("feedList"), pcTableBody: $("pcTableBody"), pcSub: $("pcSub"),
  menuBtn: $("menuBtn"), backdrop: $("backdrop"), sidebar: $("sidebar"),
};

let state = {
  clients: [], discovered: [], timelines: {}, yesterdayTimelines: {},
  yesterdayDate: "", live: {}, rules: null, rulesAt: 0, date: "",
  loading: false, pollFailed: false, lastOkAt: null,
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
/* Badge Jam PC (tambahan): format selisih Indonesia, sama kartu-baru.js. */
function fmtSelisihJam(s) {
  const a = Math.abs(Math.round(s));
  if (a < 60) return a + " detik";
  if (a < 3600) return Math.round(a / 60) + " menit";
  return (a / 3600).toFixed(1).replace(".", ",") + " jam";
}
function esc(s) {
  return String(s ?? "").replace(/[&<>\"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
}

/* ---------- fetch ---------- */
/* Satu-satunya jalur fetch API: respons 401 (sesi login tidak valid)
   langsung mengarahkan ke /login; pemanggil tidak boleh menelan 401
   menjadi data contoh. */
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
  try { await loadInner(); } finally { state.loading = false; }
}
async function loadInner() {
  const date = state.date || wibDate();
  state.date = date;
  if (window.WorkPulseCsrf) window.WorkPulseCsrf.ensureToken().catch(() => {});
  try {
    await getJSON("/health");
    if (!state.rules || Date.now() - state.rulesAt > 5 * 60 * 1000) {
      try { state.rules = await getJSON("/rules"); state.rulesAt = Date.now(); }
      catch (e) { state.rules = null; }
    }
    els.mockBanner.hidden = true;
    state.pollFailed = false;
    const [clients, discovered] = await Promise.all([getJSON("/clients"), getJSON("/clients/discovered")]);
    const timelines = {};
    await Promise.all(clients.map(async (c) => {
      try { timelines[c.client_id] = await getJSON("/clients/" + encodeURIComponent(c.client_id) + "/timeline?date=" + date); }
      catch (e) { timelines[c.client_id] = []; }
    }));
    // Timeline kemarin (sekali per hari) — untuk delta skor KPI.
    const yesterday = wibDate(new Date(Date.now() - 86400000));
    if (state.yesterdayDate !== yesterday) {
      const yTimelines = {};
      await Promise.all(clients.map(async (c) => {
        try { yTimelines[c.client_id] = await getJSON("/clients/" + encodeURIComponent(c.client_id) + "/timeline?date=" + yesterday); }
        catch (e) { yTimelines[c.client_id] = []; }
      }));
      state.yesterdayTimelines = yTimelines;
      state.yesterdayDate = yesterday;
    }
    // Live state per client ter-enroll (404 = belum ada data → tidak live).
    const live = {};
    await Promise.all(clients.map(async (c) => {
      try { live[c.client_id] = await getJSON("/clients/" + encodeURIComponent(c.client_id) + "/live"); }
      catch (e) { /* tidak ada live state untuk client ini */ }
    }));
    state.clients = clients; state.discovered = discovered; state.timelines = timelines; state.live = live;
    state.lastOkAt = new Date();
  } catch (e) {
    // 401 = sesi login tidak valid: apiFetch sudah mengarahkan ke /login.
    if ((e && e.status === 401) || (window.WorkPulseCsrf && window.WorkPulseCsrf.isLeaving && window.WorkPulseCsrf.isLeaving())) return;
    // Server tidak terjangkau -> JANGAN tampilkan data contoh. Kosongkan
    // state supaya render tidak menampilkan interval apa pun.
    state.clients = []; state.discovered = []; state.timelines = {}; state.live = {};
    els.mockBanner.hidden = false;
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
      cur.clock_offset_seconds = c.clock_offset_seconds;
      cur.clock_exceeds_threshold = c.clock_exceeds_threshold;
      map.set(c.client_id, cur);
    } catch (e) { console.warn("Entri client dilewati:", c && c.client_id, e); }
  }
  return [...map.values()];
}
/* Aktivitas terakhir PC = yang paling baru antara upload terakhir dan
   terakhir terlihat di LAN (broadcast discovery tiap 60 dtk). */
function lastActivityMs(c) {
  const times = [c.last_seen, c.seen_last].filter(Boolean).map((t) => new Date(t).getTime());
  return times.length ? Math.max(...times) : 0;
}
function allIntervals() {
  const out = [];
  for (const [cid, rows] of Object.entries(state.timelines))
    for (const r of rows) out.push({ ...r, client_id: cid });
  return out;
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
/* Status tiga arah (aturan 4) + "Belum terdaftar" untuk PC yang ditemukan
   tapi belum enroll. Lihat komentar file: idle dihitung setelah 30 menit. */
function pcStatusOf(c) {
  if (!c.enrolled) return { key: "not_enrolled", label: "Belum terdaftar", dot: "mati", sinceMs: 0 };
  const l = state.live[c.client_id];
  if (isLiveFresh(l)) {
    const st = Number(l.state);
    const sinceMs = l.since ? new Date(l.since).getTime() : 0;
    if (st === 2) return { key: "active", label: "Aktif", dot: "aktif", sinceMs };
    if (st === 1) {
      const elapsed = sinceMs ? Date.now() - sinceMs : 0;
      if (elapsed > IDLE_MIN_MS) return { key: "idle", label: "Idle", dot: "idle", sinceMs };
      return { key: "active", label: "Aktif", dot: "aktif", sinceMs };
    }
    return { key: "off", label: "Mati/terkunci", dot: "mati", sinceMs };
  }
  // Tanpa snapshot live segar: interval terakhir hari ini + kesegaran 3 menit.
  const lastAct = lastActivityMs(c);
  if (!lastAct || Date.now() - lastAct >= ONLINE_WINDOW_MS) {
    return { key: "off", label: "Mati/terkunci", dot: "mati", sinceMs: lastAct };
  }
  const tl = state.timelines[c.client_id] || [];
  if (tl.length) {
    const last = tl.slice().sort((a, b) => new Date(a.end || a.start) - new Date(b.end || b.start)).pop();
    const st = Number(last.state);
    const sinceMs = new Date(last.end || last.start).getTime();
    if (st === 2) return { key: "active", label: "Aktif", dot: "aktif", sinceMs };
    if (st === 1) return { key: "idle", label: "Idle", dot: "idle", sinceMs };
    return { key: "off", label: "Mati/terkunci", dot: "mati", sinceMs };
  }
  return { key: "off", label: "Mati/terkunci", dot: "mati", sinceMs: lastAct };
}
function statusCell(s) {
  return '<span class="status-line"><span class="dot ' + s.dot + '" aria-hidden="true"></span><span class="st">' + esc(s.label) + "</span></span>";
}
/* Aplikasi terdepan hari ini: durasi state Aktif terlama (bukan sekadar
   interval terakhir) — sama seperti Dashboard lama. */
function topAppOf(clientId) {
  const tl = state.timelines[clientId] || [];
  const appDur = {};
  for (const r of tl) {
    if (r.state === 2 && r.app) appDur[r.app] = (appDur[r.app] || 0) + (r.dur || 0);
  }
  const top = Object.entries(appDur).sort((a, b) => b[1] - a[1])[0];
  return top ? top[0] : "—";
}
/* Skor per PC hari ini (rumus Laporan, satu hari satu PC). */
function scoreOf(clientId) {
  const tl = state.timelines[clientId] || [];
  if (!CAT || !state.rules) return null;
  const perDay = (state.rules.workHours && state.rules.workHours.workMinutesPerDay) || 480;
  return CAT.computeMetrics(tl, state.rules, { workMinutes: perDay }).score;
}

/* ---------- bar produktif per jam (08.00–16.00 WIB) ---------- */
/* % PC produktif per jam = PC berbeda dengan interval kerja/rapat/
   pelatihan yang tumpang-tindih jam itu / PC berbeda dengan interval apa
   pun yang tumpang-tindih jam itu. Bar tertinggi ditandai .hot. */
function hourlyPct(rows) {
  const HOUR_MS = 3600000, WIB_MS = 7 * HOUR_MS;
  const out = [];
  for (let h = 8; h <= 16; h++) {
    const segStart = new Date(state.date + "T" + String(h).padStart(2, "0") + ":00:00+07:00").getTime();
    const segEnd = segStart + HOUR_MS;
    const anyPcs = new Set(), workPcs = new Set();
    for (const r of rows) {
      const s = new Date(r.start).getTime(), e = new Date(r.end).getTime();
      if (isNaN(s) || isNaN(e) || e <= s || e <= segStart || s >= segEnd) continue;
      anyPcs.add(r.client_id);
      if (CAT && state.rules) {
        const cat = CAT.categorize(r, state.rules).category;
        if (cat === "kerja" || cat === "rapat" || cat === "pelatihan") workPcs.add(r.client_id);
      }
    }
    out.push({ h, pct: anyPcs.size ? Math.round((workPcs.size / anyPcs.size) * 100) : 0, any: anyPcs.size });
  }
  return out;
}

/* ---------- render ---------- */
function render() {
  const clients = mergedClients();
  const enrolled = clients.filter((c) => c.enrolled);
  const rows = allIntervals();

  // Tanggal tampil: "Rabu, 25 Juni 2025 · 09.12 WIB".
  const now = new Date();
  const dayId = new Intl.DateTimeFormat("id-ID", { timeZone: TZ, weekday: "long", day: "numeric", month: "long", year: "numeric" }).format(now);
  const clock = new Intl.DateTimeFormat("id-ID", { timeZone: TZ, hour: "2-digit", minute: "2-digit", hour12: false }).format(now).replace(":", ".");
  els.dashDate.textContent = dayId + " · " + clock + " WIB";

  // --- KPI skor hari ini (H-D1: penyebut 480 menit x jumlah PC terdaftar).
  let score = null, scoreYesterday = null;
  if (CAT && state.rules) {
    const perDay = (state.rules.workHours && state.rules.workHours.workMinutesPerDay) || 480;
    score = CAT.computeMetrics(rows, state.rules, { workMinutes: perDay * Math.max(1, enrolled.length) }).score;
    const yRows = [];
    for (const list of Object.values(state.yesterdayTimelines)) yRows.push(...list);
    if (yRows.length) scoreYesterday = CAT.computeMetrics(yRows, state.rules, { workMinutes: perDay * Math.max(1, enrolled.length) }).score;
  }
  els.kpiScore.textContent = score === null ? "—" : score + "%";
  if (score === null || scoreYesterday === null) {
    els.kpiScoreSub.textContent = score === null ? "belum ada data hari ini" : "kemarin tidak ada data";
  } else if (score === scoreYesterday) {
    els.kpiScoreSub.textContent = "sama seperti kemarin";
  } else {
    const d = score - scoreYesterday;
    els.kpiScoreSub.textContent = (d > 0 ? "+" : "−") + Math.abs(d) + " poin dari kemarin";
  }

  // --- KPI status (partisi PC terdaftar: aktif / idle / mati-terkunci).
  const statuses = enrolled.map((c) => ({ c, s: pcStatusOf(c) }));
  const nActive = statuses.filter((x) => x.s.key === "active").length;
  const nIdle = statuses.filter((x) => x.s.key === "idle").length;
  const offList = statuses.filter((x) => x.s.key === "off");
  els.kpiActive.textContent = String(nActive);
  els.kpiActiveSub.textContent = "dari " + enrolled.length + " PC terdaftar";
  els.kpiIdle.textContent = String(nIdle);
  els.kpiIdleSub.textContent = "lebih dari 30 menit";
  els.kpiOff.textContent = String(offList.length);
  if (!offList.length) {
    els.kpiOffSub.textContent = "semua melapor";
  } else {
    const earliest = offList.map((x) => x.s.sinceMs || 0).filter((t) => t > 0);
    els.kpiOffSub.textContent = earliest.length
      ? "sejak " + wibTime(new Date(Math.min(...earliest)).toISOString())
      : "tidak ada data terakhir";
  }

  // --- Bar produktif per jam.
  const hours = hourlyPct(rows);
  const peak = hours.reduce((best, cur) => (cur.pct > best.pct ? cur : best), { pct: 0, h: -1 });
  els.hourlyBars.innerHTML = hours.map((x) =>
    '<i style="height:' + x.pct + '%"' + (x.h === peak.h && x.pct > 0 ? ' class="hot"' : "") +
    ' title="' + String(x.h).padStart(2, "0") + '.00: ' + x.pct + '% PC produktif"></i>').join("");
  // Persen tertulis di atas tiap bar ; puncak
  // tebal seperti label jam di bawah.
  els.hourlyPct.innerHTML = hours.map((x) =>
    "<span" + (x.h === peak.h && x.pct > 0 ? ' class="hot"' : "") + ">" + x.pct + "%</span>").join("");
  els.hourlyHours.innerHTML = hours.map((x) =>
    "<span" + (x.h === peak.h && x.pct > 0 ? ' class="hot"' : "") + ">" + String(x.h).padStart(2, "0") + "</span>").join("");
  els.hourlySub.textContent = peak.pct > 0
    ? "Jam tersibuk " + String(peak.h).padStart(2, "0") + ":00 (" + peak.pct + "% PC produktif)"
    : "Belum ada menit produktif tercatat hari ini";

  // --- Feed aktivitas terakhir (8 interval terbaru; tanpa judul jendela).
  const feed = rows.slice().sort((a, b) => new Date(b.end) - new Date(a.end)).slice(0, 8);
  els.feedList.innerHTML = feed.length ? feed.map((r) => {
    const st = [0, 1, 2, 3, 4, 5].includes(Number(r.state)) ? Number(r.state) : null;
    const host = effName(clients.find((c) => c.client_id === r.client_id) || { client_id: r.client_id });
    let dot = "mati", verb = "tidak aktif";
    if (st === 2) { dot = "aktif"; verb = "membuka " + (r.app || "—"); }
    else if (st === 1) { dot = "idle"; verb = "idle " + fmtDur(r.dur || 0); }
    else if (st === 3) { dot = "mati"; verb = "terkunci"; }
    else if (st === 4) { dot = "mati"; verb = "tidur"; }
    else if (st === 5) { dot = "mati"; verb = "mati"; }
    else if (st === 0) { dot = "mati"; verb = "masuk (boot/login)"; }
    const label = st === 2 ? "Aktif" : st === 1 ? "Idle" : "Mati/terkunci";
    return '<div class="akt"><span class="dot ' + dot + '" aria-hidden="true"></span>' +
      '<div><span class="who">' + esc(host) + "</span> " + esc(verb) +
      '<span class="when">' + wibTime(r.end) + " · " + label + " · " + fmtDur(r.dur || 0) + "</span></div></div>";
  }).join("") : '<div class="empty">Belum ada data hari ini. PC akan muncul setelah agen pertama kali melapor.</div>';

  // --- Tabel PC (terdaftar dulu, lalu ditemukan; urut nama).
  const shown = clients.slice().sort((a, b) => {
    if (!!a.enrolled !== !!b.enrolled) return a.enrolled ? -1 : 1;
    return effName(a).localeCompare(effName(b), "id-ID");
  });
  els.pcSub.textContent = enrolled.length + " PC terdaftar · " + nActive + " aktif";
  els.pcTableBody.innerHTML = shown.length ? shown.map((c) => {
    const s = pcStatusOf(c);
    const top = c.enrolled ? topAppOf(c.client_id) : "—";
    const sc = c.enrolled ? scoreOf(c.client_id) : null;
    /* Sub-baris nama PC : prefix ID 8 karakter
       (hostname sintetis = 8 karakter pertama client_id, bila PC belum
       ditemukan discovery) DIHILANGKAN — bukan sub-baris. Hostname asli
       tetap tampil di desktop bila PC diganti nama; di HP, aplikasi
       terdepan tampil sebagai sub-baris (kolom Aplikasi disembunyikan,
       prototipe HP). */
    const isSyntheticHost = (c.hostname || "") === (c.client_id || "").slice(0, 8);
    const hostSub = hasAlias(c) && !isSyntheticHost ? '<div class="sub2 pc-sub-desktop">' + esc(c.hostname) + "</div>" : "";
    const appSub = (c.enrolled && top !== "—") ? '<div class="sub2 pc-sub-mobile">' + esc(top) + "</div>" : "";
    const nameSub = hostSub + appSub;
    /* Nama PC menaut ke halaman Detail PC (Fase 2). */
    const jamBadge = (c.clock_exceeds_threshold === true && typeof c.clock_offset_seconds === "number")
      ? '<span class="badge-jam">Jam selisih ' + fmtSelisihJam(c.clock_offset_seconds) + "</span>" : "";
    return '<tr><td><a class="pc-link" href="/detail-pc.html?id=' + encodeURIComponent(c.client_id) + '"><b>' + esc(effName(c)) + "</b></a>" + jamBadge + nameSub + "</td>" +
      "<td>" + statusCell(s) + "</td>" +
      '<td class="col-app">' + esc(top) + "</td>" +
      '<td class="num">' + (sc === null ? "—" : sc + "%") + "</td>" +
      '<td><button type="button" class="btn-del" data-client-id="' + esc(c.client_id) + '" data-pc-name="' + esc(effName(c)) + '">Hapus koneksi</button></td></tr>';
  }).join("") : '<tr><td colspan="5"><div class="empty">Belum ada data hari ini. PC akan muncul setelah agen pertama kali melapor.</div></td></tr>';
}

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
/* H-D2: tombol Keluar — POST /logout dengan header CSRF, lalu ke /login. */
const btnLogout = $("btnLogout");
if (btnLogout && window.WorkPulseCsrf) btnLogout.addEventListener("click", () => window.WorkPulseCsrf.logout());

els.btnRetry.addEventListener("click", () => { load(); });

/* Hapus koneksi PC : tombol di tiap baris Daftar PC
   + modal konfirmasi (hapus-pc.js); refresh daftar lewat load() sesudah
   hapus berhasil. */
if (window.WorkPulseHapusPc) window.WorkPulseHapusPc.init({ tableBodyId: "pcTableBody", msgId: "pcFormMsg", refresh: load });

load();
setInterval(() => {
  if (window.WorkPulseCsrf && window.WorkPulseCsrf.isLeaving && window.WorkPulseCsrf.isLeaving()) return;
  if (typeof window.wpPollVisible === "function" && !window.wpPollVisible()) return;
  load();
}, POLL_MS);
