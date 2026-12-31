"use strict";
/* Detail PC — WorkPulse, tema Banua Wuhu .
   Data:
   - Kartu Sekarang: GET /clients/{id}/live (snapshot live: state, app,
     title, since, agent_version; 404 = tidak ada live state) + baris
     GET /clients (status, status_reason, last_seen, agent_version).
     Polling 2 detik, sama seperti Dashboard/Laporan/PC & Agent.
   - Ringkasan + Riwayat: GET /clients/{id}/timeline?date=YYYY-MM-DD
     per tanggal dalam rentang (pola laporan.js fetchTimelines), lalu
     CAT.computeMetrics untuk skor + detik idle. Judul jendela HANYA
     tampil di halaman ini (aturan 5).
   - Ubah nama: POST /clients/{id}/rename {display_name} (string kosong
     = hapus alias, kembali ke hostname; maks 64 karakter).
   - Cari PC: datalist dari GET /clients + /clients/discovered
     (effective name via CAT.displayNameOf); Enter/pilih → navigasi ke
     /detail-pc.html?id={client_id}.
   - Unduh CSV: dibuat di sisi klien dari riwayat yang sudah dimuat
     (kolom sama dengan /admin/export.csv); per PC + rentang.
   - Cetak: POST /admin/record-print dulu, lalu window.print() (pola
     settings.js — bila pencatatan gagal, jangan cetak).
   Nama aplikasi ramah (Microsoft Excel, Google Chrome, ...) dipetakan
   dari .exe di sini — server + halaman lain memakai nama .exe apa
   adanya; pemetaan ini hanya untuk halaman Detail (prototipe memakai
   nama ramah). Aplikasi tak dikenal: ".exe" dilepas lalu Title Case.
   Rentang "7 hari" = hari ini + 6 hari sebelumnya; "Bulan ini" = tgl 1
   s.d. hari ini. Judul ringkasan mengikuti rentang (prototipe statis
   "Ringkasan hari ini" karena mock hanya hari ini). Kolom Waktu
   menampilkan tanggal ("28 Des 08.00") bila rentang lebih dari sehari,
   supaya tidak ambigu; "Hari ini" hanya jam ("08.00"). */
const CAT = window.WorkPulseCategory;
const TZ = "Asia/Jakarta";
const POLL_MS = 2000;
const HISTORY_REFRESH_MS = 30000;
const LIVE_STALE_MS = 10 * 1000;
const IDLE_MIN_MS = 30 * 60 * 1000;
const ONLINE_WINDOW_MS = 180 * 1000;
const MAX_NAME = 64;

/* ---------- util ---------- */
function $(id) { return document.getElementById(id); }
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
function parseTime(s) {
  if (!s) return null;
  const d = new Date(s);
  return isNaN(d.getTime()) ? null : d;
}
function dateOf(isoDate) {
  return new Date(isoDate + "T00:00:00+07:00");
}
function isWorkday(isoDate) {
  const dow = dateOf(isoDate).getDay();
  return dow >= 1 && dow <= 5;
}
function addDays(isoDate, n) {
  const d = dateOf(isoDate);
  d.setTime(d.getTime() + n * 86400000);
  return wibDate(d);
}
/* Usia terakhir terlihat ("3 hari lalu") — sama dengan pc-agent.js. */
function lastSeenAge(row) {
  const d = parseTime(row.last_seen);
  if (!d) return null;
  const ms = Date.now() - d.getTime();
  if (ms < 0) return "baru saja";
  const s = Math.floor(ms / 1000);
  if (s < 10) return "baru saja";
  if (s < 60) return s + " detik lalu";
  const m = Math.floor(s / 60);
  if (m < 60) return m + " menit lalu";
  const h = Math.floor(m / 60);
  if (h < 24) return h + " jam lalu";
  return Math.floor(h / 24) + " hari lalu";
}
const MONTH_SHORT = new Intl.DateTimeFormat("id-ID", { timeZone: TZ, month: "short" });
function fmtDayShort(isoDate) {
  return String(dateOf(isoDate).getDate()) + " " + MONTH_SHORT.format(dateOf(isoDate)).replace(".", "");
}
const DAY_LONG = new Intl.DateTimeFormat("id-ID", { timeZone: TZ, weekday: "long", day: "numeric", month: "long", year: "numeric" });

/* ---------- fetch (pola laporan.js/app.js) ---------- */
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
async function postJSON(path, body) {
  const r = await apiFetch(path, { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(body) });
  if (!r.ok) {
    let msg = path + " -> " + r.status;
    try { const j = await r.json(); if (j && j.error) msg = j.error; } catch (e) { /* pakai status */ }
    throw new Error(msg);
  }
  return r.json();
}

/* ---------- nama aplikasi ramah ---------- */
const APP_NAMES = {
  "excel.exe": "Microsoft Excel",
  "winword.exe": "Microsoft Word",
  "powerpnt.exe": "Microsoft PowerPoint",
  "outlook.exe": "Microsoft Outlook",
  "onenote.exe": "Microsoft OneNote",
  "chrome.exe": "Google Chrome",
  "msedge.exe": "Microsoft Edge",
  "firefox.exe": "Mozilla Firefox",
  "notepad.exe": "Notepad",
  "code.exe": "Visual Studio Code",
  "explorer.exe": "File Explorer",
  "teams.exe": "Microsoft Teams",
  "zoom.exe": "Zoom",
  "acrord32.exe": "Adobe Acrobat Reader",
  "acrobat.exe": "Adobe Acrobat",
};
function appDisplayName(app, stateNum) {
  if (stateNum === 1) return "Idle";
  const a = String(app || "").trim();
  if (!a) return "—";
  const key = a.toLowerCase();
  if (APP_NAMES[key]) return APP_NAMES[key];
  const base = a.replace(/\.exe$/i, "").replace(/[_-]+/g, " ").trim();
  if (!base) return a;
  return base.split(/\s+/).map((w) => w.charAt(0).toUpperCase() + w.slice(1)).join(" ");
}
const STATE_STR = { 0: "boot_login_screen", 1: "desktop_idle", 2: "active_app", 3: "locked", 4: "sleep_hibernate", 5: "shutdown" };
function stateStr(n) {
  /* Server normalnya mengirim state sebagai angka; bila suatu saat
     datang sebagai string ("2" atau "active_app"), tetap dipetakan. */
  if (typeof n === "string" && Object.values(STATE_STR).includes(n)) return n;
  const num = Number(n);
  return STATE_STR[num] ?? "active_app";
}

/* ---------- elemen + state ---------- */
const els = {
  title: $("detailTitle"), date: $("detailDate"),
  search: $("searchPc"), pcList: $("pcList"), range: $("rangeSelect"),
  btnCsv: $("btnCsv"), btnPrint: $("btnPrint"), formMsg: $("formMsg"),
  banner: $("mockBanner"), bannerText: $("mockBannerText"), btnRetry: $("btnRetry"),
  nowBody: $("nowBody"), summaryTitle: $("summaryTitle"), summaryBody: $("summaryBody"),
  historyBody: $("historyBody"),
  menuBtn: $("menuBtn"), backdrop: $("backdrop"), sidebar: $("sidebar"),
};
const RANGE_LABEL = { today: "Hari ini", "7d": "7 hari terakhir", month: "Bulan ini" };
const SUMMARY_TITLE = { today: "Ringkasan hari ini", "7d": "Ringkasan 7 hari terakhir", month: "Ringkasan bulan ini" };
let state = {
  clientId: new URLSearchParams(location.search).get("id") || "",
  clients: [], discovered: [], rules: null, rulesAt: 0,
  range: "today", dates: [], intervals: [],
  pc: null, live: null,
  loading: false, pollFailed: false, renaming: false, renameDraft: null,
};

function rangeDates(range) {
  const today = wibDate();
  if (range === "7d") {
    const out = [];
    for (let i = 6; i >= 0; i--) out.push(addDays(today, -i));
    return out;
  }
  if (range === "month") {
    const y = Number(today.slice(0, 4)), m = Number(today.slice(5, 7));
    const out = [];
    for (let d = 1; d <= Number(today.slice(8, 10)); d++) {
      out.push(y + "-" + String(m).padStart(2, "0") + "-" + String(d).padStart(2, "0"));
    }
    return out;
  }
  return [today];
}
function mergedClients() {
  const map = new Map();
  for (const d of state.discovered) {
    if (!d || !d.client_id) continue;
    map.set(d.client_id, { ...d, enrolled: true });
  }
  for (const c of state.clients) {
    if (!c || !c.client_id) continue;
    const cur = map.get(c.client_id) || { client_id: c.client_id, hostname: c.client_id.slice(0, 8), lan_ip: "—", enrolled: true };
    cur.last_seen = c.last_seen; cur.display_name = c.display_name;
    cur.status = c.status; cur.status_reason = c.status_reason;
    cur.agent_version = c.agent_version;
    map.set(c.client_id, cur);
  }
  return [...map.values()];
}
function effName(c) {
  if (!c) return "";
  if (CAT && typeof CAT.displayNameOf === "function") return CAT.displayNameOf(c);
  /* Butir 7: hostname sintetis (8 karakter pertama client_id) bukan nama —
     PC tanpa nama tampil "PC belum bernama". */
  if (typeof c.display_name === "string" && c.display_name.trim() !== "") return c.display_name.trim();
  var h = c.hostname;
  var synthetic = typeof h === "string" && h !== "" &&
    typeof c.client_id === "string" && h === c.client_id.slice(0, 8);
  if (typeof h === "string" && h !== "" && !synthetic) return h;
  return "PC belum bernama";
}
function showFormMsg(text, isError) {
  els.formMsg.hidden = !text;
  els.formMsg.textContent = text || "";
  els.formMsg.style.color = isError ? "var(--danger, #ff9d94)" : "var(--ink-3)";
}
function showBanner(show, text) { if (show && window.WorkPulseCsrf && window.WorkPulseCsrf.isLeaving && window.WorkPulseCsrf.isLeaving()) return;
  els.banner.hidden = !show;
  if (text) els.bannerText.textContent = text;
}

/* ---------- load ---------- */
async function loadClients() {
  const [clients, discovered] = await Promise.all([getJSON("/clients"), getJSON("/clients/discovered")]);
  state.clients = clients || [];
  state.discovered = discovered || [];
  if (!state.rules || Date.now() - state.rulesAt > 5 * 60 * 1000) {
    try { state.rules = await getJSON("/rules"); state.rulesAt = Date.now(); }
    catch (e) { state.rules = null; }
  }
  state.pc = mergedClients().find((c) => c.client_id === state.clientId) || null;
  // Datalist "Cari PC": nama efektif semua PC terdaftar.
  els.pcList.innerHTML = mergedClients()
    .map((c) => "<option value=\"" + esc(effName(c)) + "\"></option>").join("");
}
async function loadRange() {
  state.dates = rangeDates(state.range);
  /* Hitung tanggal yang gagal dimuat: bila SEMUA tanggal gagal (bukan
     sekadar tidak ada data), tampilkan banner — jangan diam-diam
     menampilkan "Belum ada aktivitas" seolah tidak ada data. */
  let failed = 0;
  const perDate = await Promise.all(state.dates.map(async (date) => {
    try { return await getJSON("/clients/" + encodeURIComponent(state.clientId) + "/timeline?date=" + date); }
    catch (e) { failed++; return []; }
  }));
  state.intervals = perDate.flat().filter(Boolean)
    .sort((a, b) => new Date(a.start) - new Date(b.start));
  if (failed > 0 && failed === state.dates.length) {
    showBanner(true, "Gagal memuat riwayat — server tidak menjawab. Coba lagi.");
  }
  renderSummary();
  renderHistory();
  /* Kartu Sekarang (fallback tanpa live segar) memakai interval terakhir
     hari ini — muat ulang setelah interval tiba, bukan hanya saat polling. */
  renderNow();
}
async function loadLive() {
  try { state.live = await getJSON("/clients/" + encodeURIComponent(state.clientId) + "/live"); }
  catch (e) { state.live = null; }
  renderNow();
}
async function load() {
  if (state.loading) return;
  state.loading = true;
  try {
    await getJSON("/health");
    if (!state.clientId) {
      showBanner(false);
      els.title.textContent = "Detail PC";
      els.date.textContent = DAY_LONG.format(new Date());
      els.nowBody.innerHTML = "<tr><td colspan=\"2\">Pilih PC lewat kolom Cari PC di atas, atau buka dari tabel Daftar PC.</td></tr>";
      els.summaryBody.innerHTML = "<tr><td colspan=\"2\">Pilih PC untuk melihat ringkasan.</td></tr>";
      els.historyBody.innerHTML = "<tr><td colspan=\"4\">Pilih PC untuk melihat riwayat aktivitas.</td></tr>";
      await loadClients();
      state.pollFailed = false;
      return;
    }
    await loadClients();
    if (!state.pc) {
      showBanner(true, "PC tidak ditemukan: " + state.clientId + ". Periksa daftar PC di halaman PC & Agent.");
      els.title.textContent = "Detail PC";
      /* Jangan biarkan panel sebagai skeleton — kosongkan dengan jelas. */
      els.nowBody.innerHTML = "<tr><td colspan=\"2\">—</td></tr>";
      els.summaryBody.innerHTML = "<tr><td colspan=\"2\">—</td></tr>";
      els.historyBody.innerHTML = "<tr><td colspan=\"4\">—</td></tr>";
      state.pollFailed = false;
      return;
    }
    showBanner(false);
    els.title.textContent = "Detail " + effName(state.pc);
    els.date.textContent = DAY_LONG.format(new Date());
    await Promise.all([loadRange(), loadLive()]);
    state.pollFailed = false;
  } catch (e) {
    state.pollFailed = true;
    showBanner(true, "Server tidak terjangkau. Data tidak dapat dimuat — coba lagi.");
  } finally { state.loading = false; }
}
async function pollLight() {
  if (!state.clientId || !state.pc) return;
  try {
    await loadClients();
    state.pc = mergedClients().find((c) => c.client_id === state.clientId) || state.pc;
    await loadLive();
    // Ringkasan "Terakhir terlihat" mengikuti last_seen terbaru.
    renderSummary();
  } catch (e) { /* biarkan banner dari load() berikutnya; polling tetap jalan */ }
}

/* ---------- render ---------- */
function liveFresh() {
  const l = state.live;
  return !!l && !!l.updated_at && Date.now() - new Date(l.updated_at).getTime() < LIVE_STALE_MS;
}
/* Status tanpa live segar — SAMA seperti pc-agent.js/laporan.js
   (pcStatusOf): aktivitas terakhir < 3 menit + interval terakhir hari
   ini. PENTING: status server HANYA "online" / "agent_issue" /
   "pc_off" / "not_enrolled" (ClientHealth) — TIDAK ada "off"/"idle",
   jadi JANGAN membandingkan pc.status dengan "off"/"idle" (draf awal
   salah menampilkan "Mati/terkunci" untuk PC online yang live-nya
   basi). "not_enrolled" ditampilkan apa adanya (bukan mati). */
function pcStatusFallback() {
  const pc = state.pc;
  if (!pc) return { label: "Mati/terkunci", dot: "mati" };
  if (pc.status === "not_enrolled") return { label: "Belum terdaftar", dot: "mati" };
  const lastAct = pc.last_seen ? new Date(pc.last_seen).getTime() : 0;
  if (!lastAct || Date.now() - lastAct >= ONLINE_WINDOW_MS) return { label: "Mati/terkunci", dot: "mati" };
  const today = wibDate();
  const todays = state.intervals.filter((iv) => iv.start && wibDate(new Date(iv.start)) === today);
  if (todays.length) {
    const last = todays.slice().sort((a, b) => new Date(a.end || a.start) - new Date(b.end || b.start)).pop();
    const st = Number(last.state);
    if (st === 2) return { label: "Aktif", dot: "aktif" };
    if (st === 1) return { label: "Idle", dot: "idle" };
  }
  return { label: "Mati/terkunci", dot: "mati" };
}
function renderNow() {
  const pc = state.pc;
  if (!pc) { els.nowBody.innerHTML = "<tr><td colspan=\"2\">—</td></tr>"; return; }
  const l = state.live;
  let first;
  if (liveFresh()) {
    const st = Number(l.state);
    const sinceMs = l.since ? new Date(l.since).getTime() : 0;
    const dur = sinceMs ? fmtDur(Math.max(0, (Date.now() - sinceMs) / 1000)) : "—";
    let label = "Mati/terkunci", dot = "mati";
    if (st === 2) { label = "Aktif"; dot = "aktif"; }
    else if (st === 1) {
      if (sinceMs && Date.now() - sinceMs > IDLE_MIN_MS) { label = "Idle"; dot = "idle"; }
      else { label = "Aktif"; dot = "aktif"; }
    }
    const app = appDisplayName(l.app, st);
    const title = (l.title || "").trim();
    first = "<tr><td><span class=\"dot " + dot + "\"></span><b>" + esc(app) + "</b>"
      + (title ? "<br><small style=\"color:var(--ink-3)\">" + esc(title) + "</small>" : "")
      + "</td><td class=\"num\">" + esc(label) + " · " + esc(dur) + "</td></tr>";
  } else {
    const s = pcStatusFallback();
    const age = lastSeenAge(pc);
    first = "<tr><td><span class=\"dot " + s.dot + "\"></span><b>" + esc(s.label) + "</b>"
      + "<br><small style=\"color:var(--ink-3)\">Terakhir terlihat " + esc(age || "—") + "</small>"
      + "</td><td class=\"num\">—</td></tr>";
  }
  const name = effName(pc);
  const second = state.renaming
    ? "<tr><td>Nama PC</td><td class=\"num\"><span class=\"rename-edit\"><input id=\"renameInput\" type=\"text\" maxlength=\"" + MAX_NAME + "\" value=\"" + esc(state.renameDraft !== null ? state.renameDraft : (pc.display_name || "")) + "\" placeholder=\"" + esc(pc.hostname || name) + "\" aria-label=\"Nama tampilan baru\">"
      + "<button class=\"btn-link\" id=\"renameSave\" type=\"button\">Simpan</button>"
      + "<button class=\"btn-link\" id=\"renameCancel\" type=\"button\">Batal</button></span></td></tr>"
    : "<tr><td>Nama PC</td><td class=\"num\">" + esc(name) + " · <button class=\"btn-link\" id=\"renameBtn\" type=\"button\">Ubah nama</button></td></tr>";
  // Polling 2 detik me-render ulang tabel ini: tanpa penjagaan ini
  // input nama dibuat ulang dari display_name lama dan ketikan
  // pengguna terhapus sendiri tiap polling (bug trial rc1).
  const prevInput = state.renaming ? $("renameInput") : null;
  const prevSel = prevInput && document.activeElement === prevInput
    ? { start: prevInput.selectionStart, end: prevInput.selectionEnd } : null;
  if (prevInput) state.renameDraft = prevInput.value;
  els.nowBody.innerHTML = first + second;
  if (state.renaming) {
    const input = $("renameInput");
    const save = $("renameSave"), cancel = $("renameCancel");
    if (input) {
      input.addEventListener("input", () => { state.renameDraft = input.value; });
      input.focus();
      if (prevSel) {
        try { input.setSelectionRange(prevSel.start, prevSel.end); } catch (e) { /* abaikan */ }
      }
    }
    if (save) save.addEventListener("click", saveRename);
    if (cancel) cancel.addEventListener("click", () => { state.renaming = false; state.renameDraft = null; renderNow(); });
    if (input) input.addEventListener("keydown", (e) => {
      if (e.key === "Enter") saveRename();
      if (e.key === "Escape") { state.renaming = false; state.renameDraft = null; renderNow(); }
    });
  } else {
    const btn = $("renameBtn");
    if (btn) btn.addEventListener("click", () => { state.renaming = true; state.renameDraft = null; renderNow(); });
  }
}
async function saveRename() {
  const input = $("renameInput");
  if (!input) return;
  const name = input.value.trim();
  if (name.length > MAX_NAME) { showFormMsg("Nama tampilan maksimal " + MAX_NAME + " karakter.", true); return; }
  try {
    const res = await postJSON("/clients/" + encodeURIComponent(state.clientId) + "/rename", { display_name: name });
    state.renaming = false; state.renameDraft = null;
    // Perbarui nama di mana-mana dari jawaban server (effective_name).
    await loadClients();
    state.pc = mergedClients().find((c) => c.client_id === state.clientId) || state.pc;
    els.title.textContent = "Detail " + effName(state.pc);
    renderNow();
    showFormMsg(name === "" ? "Nama tampilan dihapus — kembali ke nama asli PC." : "Nama PC diubah menjadi \"" + (res.effective_name || name) + "\".", false);
  } catch (e) {
    showFormMsg("Gagal mengubah nama: " + e.message, true);
  }
}
function renderSummary() {
  const pc = state.pc;
  if (!pc) { els.summaryBody.innerHTML = "<tr><td colspan=\"2\">—</td></tr>"; return; }
  els.summaryTitle.textContent = SUMMARY_TITLE[state.range] || SUMMARY_TITLE.today;
  const perDay = (state.rules && state.rules.workHours && state.rules.workHours.workMinutesPerDay) || 480;
  const workdays = state.dates.filter(isWorkday).length;
  let score = null, idleSec = 0;
  if (state.intervals.length && CAT && typeof CAT.computeMetrics === "function") {
    const m = CAT.computeMetrics(state.intervals, state.rules, { workMinutes: perDay * Math.max(1, workdays) });
    score = m.score;
    idleSec = (m.seconds && m.seconds.idle) || 0;
  } else if (state.intervals.length) {
    idleSec = state.intervals.reduce((s, iv) => s + (Number(iv.state) === 1 ? (iv.dur || 0) : 0), 0);
  }
  const age = lastSeenAge(pc);
  els.summaryBody.innerHTML =
    "<tr><td>Produktif</td><td class=\"num\">" + (score === null || score === undefined ? "—" : score + "%") + "</td></tr>"
    + "<tr><td>Idle</td><td class=\"num\">" + fmtDur(idleSec) + "</td></tr>"
    + "<tr><td>Terakhir terlihat</td><td class=\"num\">" + esc(age || "—") + "</td></tr>";
}
function renderHistory() {
  const rows = state.intervals;
  if (!rows.length) {
    els.historyBody.innerHTML = "<tr><td colspan=\"4\">Belum ada aktivitas pada rentang ini.</td></tr>";
    return;
  }
  const multiDay = state.dates.length > 1;
  els.historyBody.innerHTML = rows.map((iv) => {
    const st = Number(iv.state);
    const start = iv.start ? new Date(iv.start) : null;
    const waktu = start
      ? (multiDay ? fmtDayShort(wibDate(start)) + " " : "") + wibTime(start)
      : "—";
    const app = appDisplayName(iv.app, st);
    const title = st === 1 ? "—" : ((iv.title || "").trim() || "—");
    return "<tr><td>" + esc(waktu) + "</td><td><b>" + esc(app) + "</b></td><td>" + esc(title) + "</td><td class=\"num\">" + esc(fmtDur(iv.dur || 0)) + "</td></tr>";
  }).join("");
}

/* ---------- Cari PC ---------- */
function findPcByName(q) {
  const needle = String(q || "").trim().toLowerCase();
  if (!needle) return null;
  const all = mergedClients();
  return all.find((c) => effName(c).toLowerCase() === needle)
    || all.find((c) => String(c.client_id).toLowerCase() === needle)
    || null;
}
function goToPc() {
  const pc = findPcByName(els.search.value);
  if (!pc) {
    showFormMsg("PC tidak ditemukan: \"" + els.search.value.trim() + "\".", true);
    return;
  }
  if (pc.client_id === state.clientId) { showFormMsg("", false); els.search.value = ""; return; }
  location.href = "/detail-pc.html?id=" + encodeURIComponent(pc.client_id);
}

/* ---------- CSV ---------- */
function neutralizeFormula(v) {
  const s = String(v ?? "");
  const t = s.replace(/^[ \t]+/, "");
  if (t.length === 0) return s;
  const c = t[0];
  if (c === "=" || c === "+" || c === "-" || c === "@" || c === "|" || c === "\t" || c === "\r")
    return "'" + s;
  return s;
}
function csvField(v) {
  const s = neutralizeFormula(String(v ?? ""));
  return /[",\r\n]/.test(s) ? "\"" + s.replace(/"/g, "\"\"") + "\"" : s;
}
async function recordCsv(kind, name) {
  try {
    await postJSON("/admin/record-csv", { type: kind, name: name || "" });
  } catch (e) {
    showFormMsg("Pencatatan unduhan CSV gagal (data tetap diunduh): " + e.message, true);
  }
}
function downloadCsv() {
  if (!state.pc) { showFormMsg("Pilih PC terlebih dahulu.", true); return; }
  const head = "client_id,start,end,dur_seconds,state,app,title";
  const lines = state.intervals.map((iv) => [
    csvField(state.clientId),
    csvField(iv.start || ""),
    csvField(iv.end || ""),
    iv.dur || 0,
    csvField(stateStr(iv.state)),
    csvField(iv.app || ""),
    csvField(iv.title || ""),
  ].join(","));
  const blob = new Blob([[head].concat(lines).join("\n") + "\n"], { type: "text/csv;charset=utf-8" });
  const a = document.createElement("a");
  const today = wibDate();
  const safe = effName(state.pc).replace(/[^A-Za-z0-9._-]+/g, "-") || "PC";
  void recordCsv("detail PC", effName(state.pc));
  a.href = URL.createObjectURL(blob);
  a.download = "workpulse-" + safe + "-" + state.range + "-" + today + ".csv";
  document.body.appendChild(a);
  a.click();
  a.remove();
  setTimeout(() => URL.revokeObjectURL(a.href), 5000);
}

/* ---------- Cetak ---------- */
async function doPrint() {
  /* Tanpa PC terpilih, jangan mencatat maupun mencetak (pola CSV). */
  if (!state.pc) { showFormMsg("Pilih PC terlebih dahulu.", true); return; }
  try {
    /* Catat dulu; bila gagal, JANGAN cetak (pola settings.js). */
    await postJSON("/admin/record-print", {});
    window.print();
  } catch (e) {
    showFormMsg("Gagal mencatat: " + e.message + " — laporan tidak dicetak.", true);
  }
}

/* ---------- drawer + logout + retry ---------- */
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
els.range.addEventListener("change", async () => {
  state.range = els.range.value;
  showFormMsg("", false);
  try { await loadRange(); }
  catch (e) { showBanner(true, "Gagal memuat riwayat — coba lagi."); }
});
els.search.addEventListener("change", goToPc);
els.search.addEventListener("keydown", (e) => { if (e.key === "Enter") { e.preventDefault(); goToPc(); } });
els.btnCsv.addEventListener("click", downloadCsv);
els.btnPrint.addEventListener("click", doPrint);

load();
setInterval(() => {
  if (typeof window.wpPollVisible === "function" && !window.wpPollVisible()) return;
  pollLight();
}, POLL_MS);
setInterval(() => {
  if (typeof window.wpPollVisible === "function" && !window.wpPollVisible()) return;
  if (state.clientId && state.pc) loadRange().catch(() => { /* banner sudah ditangani loadRange */ });
}, HISTORY_REFRESH_MS);
