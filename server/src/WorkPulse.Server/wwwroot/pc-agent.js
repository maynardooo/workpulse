/* PC & Agent — tema Banua Wuhu , diterapkan dari prototipe PC & Agent.
   Menggantikan tema lama.
   Sumber data: GET /clients/agents (lihat ReadEndpoints.BuildAgentRow)
   + GET /clients/{id}/live + GET /clients/{id}/timeline?date=YYYY-MM-DD
   (hari ini, untuk Aplikasi terdepan + Skor) + GET /rules (cache 5
   menit). Polling 2 detik, GET saja, tanpa POST.
   Tanpa data contoh: bila server tidak menjawab, tampilkan keadaan
   error yang jujur (banner) dengan data terakhir, bukan data contoh.
   Status tiga arah (aturan 4): Aktif (lingkaran), Idle (kotak),
   Mati/terkunci (cincin); PC yang ditemukan tapi belum terdaftar tampil
   "Belum terdaftar". Idle dihitung setelah 30 menit tanpa input
   (snapshot live segar: state 1 + sejak > 30 menit). Agent aktif =
   snapshot live diperbarui dalam 1 menit terakhir (heartbeat < 1 mnt).
   Skor hari ini = rumus Laporan (category.js computeMetrics, satu hari
   satu PC). Tanpa CDN/framework. */
"use strict";

const TZ = "Asia/Jakarta";
const POLL_MS = 2000;
const UNKNOWN_VERSION = "tidak diketahui";
const LIVE_STALE_MS = 10 * 1000;
const IDLE_MIN_MS = 30 * 60 * 1000;
const ONLINE_WINDOW_MS = 180 * 1000;
const CAT = window.WorkPulseCategory;

let rows = [];
let live = {};
let todayTimelines = {};
let rules = null, rulesAt = 0;
let pollTimer = null;
let lastOkAt = null;
let latestVersion = null;
let pollInFlight = false;
/* Panel "Filter PC" (prototipe detail PC, Fase 2): teks cari
   nama PC + filter status ("all"/"active"/"idle"/"off"). Hanya
   memengaruhi tabel Daftar PC; hitungan KPI tetap seluruh PC. */
let searchText = "";
let statusFilter = "all";

const $ = (id) => document.getElementById(id);
const bodyEl = $("agentsBody");
const errBanner = $("errBanner");

/* ---------- Drawer sidebar di HP + tombol Keluar (pola sama seperti app.js) ---------- */
const sidebarEl = $("sidebar");
const backdropEl = $("backdrop");
function closeDrawer() { sidebarEl.classList.remove("open"); backdropEl.classList.remove("show"); $("menuBtn").setAttribute("aria-expanded", "false"); }
$("menuBtn").addEventListener("click", () => {
  const open = !sidebarEl.classList.contains("open");
  sidebarEl.classList.toggle("open", open);
  backdropEl.classList.toggle("show", open);
  $("menuBtn").setAttribute("aria-expanded", String(open));
});
backdropEl.addEventListener("click", closeDrawer);
const btnLogout = $("btnLogout");
if (btnLogout && window.WorkPulseCsrf) btnLogout.addEventListener("click", () => window.WorkPulseCsrf.logout());

/* ---------- Waktu (WIB, 24 jam) ---------- */
const timeFmt = new Intl.DateTimeFormat("id-ID", {
  timeZone: TZ, hour: "2-digit", minute: "2-digit", hour12: false,
});
const dateFmt = new Intl.DateTimeFormat("id-ID", {
  timeZone: TZ, day: "2-digit", month: "2-digit", year: "numeric",
});
/* Bulan + tahun LIVE di bawah judul (prototipe detail PC,
   "Desember 2026") — dari tanggal sekarang, berubah otomatis tiap
   ganti bulan, bukan hardcode. */
const MONTH_LONG = new Intl.DateTimeFormat("id-ID", {
  timeZone: TZ, month: "long", year: "numeric",
});
function wibDate(d = new Date()) {
  return new Intl.DateTimeFormat("en-CA", { timeZone: TZ, year: "numeric", month: "2-digit", day: "2-digit" }).format(d);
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
function parseTime(iso) {
  if (!iso) return null;
  const d = new Date(iso);
  return Number.isNaN(d.getTime()) ? null : d;
}
/* "baru saja" / "12 menit lalu" / "kemarin 16:42" / "12/01/2026 16:42"
   (DD/MM/YYYY). */
function formatSince(iso) {
  const d = parseTime(iso);
  if (!d) return "—";
  const now = new Date();
  const ageMs = now - d;
  if (ageMs < 0) return "baru saja";
  const secs = Math.floor(ageMs / 1000);
  if (secs < 10) return "baru saja";
  if (secs < 60) return secs + " detik lalu";
  const mins = Math.floor(secs / 60);
  if (mins < 60) return mins + " menit lalu";
  const hours = Math.floor(mins / 60);
  if (hours < 24 && d.toDateString() === now.toDateString()) return "hari ini " + timeFmt.format(d);
  const yesterday = new Date(now);
  yesterday.setDate(now.getDate() - 1);
  if (d.toDateString() === yesterday.toDateString()) return "kemarin " + timeFmt.format(d);
  return dateFmt.format(d) + " " + timeFmt.format(d);
}

/* ---------- Bahasa umum  ---------- */
/* Status_reason server memakai istilah teknis (live/upload/discovery/
   enroll/LAN); tampilkan dalam bahasa umum dengan arti yang sama.
   Hanya dipakai untuk status online/upload/agent_issue (di pc_off /
   not_enrolled, sub-baris "Terakhir terlihat" sudah membawa infonya).
   Bila formatnya tidak dikenali, tampilkan apa adanya (bukan hilang). */
function plainReason(reason) {
  let m;
  if ((m = /^Live (.+) lalu$/.exec(reason))) return "Melapor " + m[1] + " lalu";
  if ((m = /^Upload (.+) lalu · live tidak ada (.+)$/.exec(reason))) return "Mengirim data " + m[1] + " lalu · tidak ada kabar " + m[2];
  if ((m = /^Upload (.+) lalu · belum ada live$/.exec(reason))) return "Mengirim data " + m[1] + " lalu · belum ada kabar";
  if ((m = /^PC terlihat di LAN (.+) lalu tapi tidak ada live\/upload (.+)$/.exec(reason))) return "PC terlihat di jaringan " + m[1] + " lalu tapi tidak ada kabar " + m[2];
  return reason;
}
/* Usia terakhir terlihat ("3 hari lalu") untuk sub-baris PC — dari
   last_seen (maksimum live/upload/discovery, dihitung server). */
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

/* ---------- Versi ---------- */
/* "Terbaru" = versi tertinggi yang TERLIHAT dari data (bukan rilis resmi:
   server belum punya konsep versi terbaru). Bila tidak ada versi yang
   diketahui, null. */
function versionParts(v) {
  const core = String(v).split("-")[0].split("+")[0];
  return core.split(".").map((p) => {
    const n = parseInt(p, 10);
    return Number.isNaN(n) ? 0 : n;
  });
}
function compareVersions(a, b) {
  const pa = versionParts(a);
  const pb = versionParts(b);
  const len = Math.max(pa.length, pb.length);
  for (let i = 0; i < len; i++) {
    const diff = (pa[i] || 0) - (pb[i] || 0);
    if (diff !== 0) return diff;
  }
  return 0;
}
function computeLatestVersion(list) {
  let best = null;
  for (const r of list) {
    if (!r.agent_version || r.agent_version === UNKNOWN_VERSION) continue;
    if (best === null || compareVersions(r.agent_version, best) > 0) best = r.agent_version;
  }
  return best;
}
function needsUpdate(row) {
  return latestVersion !== null
    && row.agent_version
    && row.agent_version !== UNKNOWN_VERSION
    && compareVersions(row.agent_version, latestVersion) < 0;
}

function el(tag, cls, text) {
  const n = document.createElement(tag);
  if (cls) n.className = cls;
  if (text !== undefined && text !== null) n.textContent = text;
  return n;
}
/* Nama efektif PC (revisi layout final 2026-12-28, butir 7): PC tanpa
   nama tampil "PC belum bernama", bukan ID 8 karakter. Hostname sintetis
   (8 karakter pertama client_id, dipasang merge saat PC belum ditemukan
   discovery) dianggap TIDAK ADA nama. */
function displayName(row) {
  if (row.display_name && String(row.display_name).trim() !== "") return String(row.display_name).trim();
  var h = row.hostname;
  var synthetic = typeof h === "string" && h !== "" &&
    typeof row.client_id === "string" && h === row.client_id.slice(0, 8);
  if (typeof h === "string" && h !== "" && !synthetic) return h;
  return "PC belum bernama";
}

/* ---------- Status tiga arah (aturan 4) ---------- */
function isLiveFresh(l) {
  return !!l && !!l.updated_at && Date.now() - new Date(l.updated_at).getTime() < LIVE_STALE_MS;
}
function lastActivityMs(row) {
  const t = row.last_seen ? new Date(row.last_seen).getTime() : 0;
  return Number.isNaN(t) ? 0 : t;
}
/* Sama seperti Dashboard (app.js): idle dihitung setelah 30 menit tanpa
   input; tanpa snapshot live segar, dipakai interval terakhir hari ini +
   kesegaran aktivitas 3 menit. */
function pcStatusOf(row) {
  if (!row.enrolled) return { key: "not_enrolled", label: "Belum terdaftar", dot: "mati", sinceMs: 0 };
  const l = live[row.client_id];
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
  const lastAct = lastActivityMs(row);
  if (!lastAct || Date.now() - lastAct >= ONLINE_WINDOW_MS) {
    return { key: "off", label: "Mati/terkunci", dot: "mati", sinceMs: lastAct };
  }
  const tl = todayTimelines[row.client_id] || [];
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
function topAppOf(clientId) {
  const tl = todayTimelines[clientId] || [];
  const appDur = {};
  for (const r of tl) {
    if (r.state === 2 && r.app) appDur[r.app] = (appDur[r.app] || 0) + (r.dur || 0);
  }
  const top = Object.entries(appDur).sort((a, b) => b[1] - a[1])[0];
  return top ? top[0] : "—";
}
function scoreOf(clientId) {
  const tl = todayTimelines[clientId] || [];
  if (!CAT || !rules) return null;
  const perDay = (rules.workHours && rules.workHours.workMinutesPerDay) || 480;
  return CAT.computeMetrics(tl, rules, { workMinutes: perDay }).score;
}

/* ---------- Render ---------- */
function renderKpis() {
  const enrolled = rows.filter((r) => r.enrolled);
  const statuses = enrolled.map((r) => ({ r, s: pcStatusOf(r) }));
  /* Hitungan SALING EKSKLUSIF (revisi layout final 2026-12-28, butir 3 —
     MENGUBAH keputusan hitungan independen sebelumnya, total 4 untuk 3 PC
     sudah tidak berlaku). Setiap PC terdaftar masuk TEPAT SATU bucket,
     karena pcStatusOf() memberi tepat satu key per PC (aturan prioritas,
     sesuai urutan di pcStatusOf): aktif bila snapshot live segar berisi
     state 2, atau state 1 yang baru <=30 menit, atau interval terakhir
     hari ini state 2 (dalam jendela online 3 menit); idle bila state 1
     sudah >30 menit atau interval terakhir hari ini state 1; mati/
     terkunci bila tidak ada keduanya. PC belum terdaftar tidak dihitung.
     Jadi aktif + idle + mati = jumlah PC terdaftar. "Perlu pembaruan"
     dimensi terpisah (versi agent), bukan bagian partisi ini.
     Label "Agent aktif" dipertahankan (prototipe PC & Agent.html:
     bucket pertama bernama "Agent aktif", 18+2+1=21=total); sub "heartbeat
     kurang dari 1 menit" juga dipertahankan sesuai prototipe. */
  const activeCount = statuses.filter((x) => x.s.key === "active").length;
  const idleCount = statuses.filter((x) => x.s.key === "idle").length;
  const offList = statuses.filter((x) => x.s.key === "off");
  const updates = rows.filter((r) => needsUpdate(r));

  $("kpiAgentActive").textContent = String(activeCount);
  $("kpiIdle").textContent = String(idleCount);
  $("kpiOff").textContent = String(offList.length);
  if (!offList.length) {
    $("kpiOffSub").textContent = "semua melapor";
  } else {
    const earliest = offList.map((x) => x.s.sinceMs || 0).filter((t) => t > 0);
    $("kpiOffSub").textContent = earliest.length
      ? "sejak " + timeFmt.format(new Date(Math.min(...earliest)))
      : "tidak ada data terakhir";
  }
  $("kpiUpdate").textContent = String(updates.length);
  $("kpiUpdateSub").textContent = latestVersion === null
    ? "terbaru: tidak diketahui"
    : "versi di bawah " + latestVersion;
}

function renderTable() {
  bodyEl.replaceChildren();

  if (rows.length === 0) {
    $("paSub").textContent = "0 PC";
    const tr = el("tr");
    const td = el("td", "empty", "Belum ada data. PC akan muncul setelah agen pertama kali melapor.");
    td.colSpan = 5;
    tr.appendChild(td);
    bodyEl.appendChild(tr);
    return;
  }

  /* Filter (cari nama + status), digabung (AND). Status memakai
     kunci pcStatusOf: "Mati" = off (Mati/terkunci); "Belum terdaftar"
     (not_enrolled) hanya tampil pada "Semua status". Pencarian:
     sebagian, tidak peka huruf besar/kecil, pada nama efektif atau ID. */
  const q = searchText.trim().toLowerCase();
  const shown = rows.slice().sort((a, b) => {
    if (!!a.enrolled !== !!b.enrolled) return a.enrolled ? -1 : 1;
    return displayName(a).localeCompare(displayName(b), "id-ID");
  }).filter((row) => {
    if (statusFilter !== "all" && pcStatusOf(row).key !== statusFilter) return false;
    if (q && !displayName(row).toLowerCase().includes(q) && !String(row.client_id || "").toLowerCase().includes(q)) return false;
    return true;
  });
  const filtered = q !== "" || statusFilter !== "all";
  $("paSub").textContent = filtered ? shown.length + " dari " + rows.length + " PC" : rows.length + " PC";
  if (shown.length === 0) {
    const tr = el("tr");
    const td = el("td", "empty", "Tidak ada PC yang cocok dengan filter.");
    td.colSpan = 6;
    tr.appendChild(td);
    bodyEl.appendChild(tr);
    return;
  }
  for (const row of shown) {
    const tr = document.createElement("tr");
    const topApp = row.enrolled ? topAppOf(row.client_id) : "—";

    /* Sub-baris nama PC :
       PC mati/belum terdaftar -> "Terakhir terlihat X lalu" (atau
       "Belum pernah terlihat"); PC lain -> "{aplikasi} · agent {versi}"
       HANYA di HP (di desktop kolom Aplikasi terdepan + Agent sudah
       menampilkannya). Sub-baris hostname/IP lama dihapus (tidak ada
       di desain). Nama PC menaut ke halaman Detail PC (Fase 2). */
    const pcTd = el("td");
    const nameLink = el("a", "pc-link");
    nameLink.href = "/detail-pc.html?id=" + encodeURIComponent(row.client_id);
    nameLink.appendChild(el("b", null, displayName(row)));
    pcTd.appendChild(nameLink);
    if (row.status === "pc_off" || row.status === "not_enrolled") {
      const age = lastSeenAge(row);
      pcTd.appendChild(el("div", "sub2", age ? "Terakhir terlihat " + age : "Belum pernah terlihat"));
    } else {
      const ver = row.agent_version && row.agent_version !== UNKNOWN_VERSION ? row.agent_version : null;
      const sub = [topApp !== "—" ? topApp : null, ver ? "agent " + ver : null].filter(Boolean).join(" · ");
      if (sub) pcTd.appendChild(el("div", "sub2 pc-sub-mobile", sub));
    }
    tr.appendChild(pcTd);

    const stTd = el("td");
    const s = pcStatusOf(row);
    const stLine = el("span", "status-line");
    stLine.appendChild(el("span", "dot " + s.dot));
    stLine.appendChild(el("span", "st", s.label));
    stTd.appendChild(stLine);
    /* Alasan status (bahasa umum) hanya bila sub-baris PC belum membawa
       infonya: di pc_off/not_enrolled, "Terakhir terlihat" di atas sudah
       cukup — menampilkan status_reason di sini akan menduplikasi. */
    if (row.status_reason && row.status !== "pc_off" && row.status !== "not_enrolled") {
      stTd.appendChild(el("div", "sub2", plainReason(row.status_reason)));
    }
    tr.appendChild(stTd);

    tr.appendChild(el("td", "col-app", topApp));

    const verTd = el("td", "col-agent");
    if (!row.agent_version || row.agent_version === UNKNOWN_VERSION) {
      verTd.appendChild(el("span", null, UNKNOWN_VERSION));
    } else {
      verTd.appendChild(el("span", needsUpdate(row) ? "ver-old" : null, row.agent_version));
      if (needsUpdate(row)) verTd.appendChild(document.createTextNode(" · perlu update"));
    }
    tr.appendChild(verTd);

    const sc = row.enrolled ? scoreOf(row.client_id) : null;
    tr.appendChild(el("td", "num", sc === null ? "—" : sc + "%"));

    const delTd = el("td");
    const delBtn = el("button", "btn-del", "Hapus koneksi");
    delBtn.type = "button";
    delBtn.setAttribute("data-client-id", row.client_id);
    delBtn.setAttribute("data-pc-name", displayName(row));
    delTd.appendChild(delBtn);
    tr.appendChild(delTd);

    bodyEl.appendChild(tr);
  }
}

function render() {
  latestVersion = computeLatestVersion(rows);
  /* Sub-judul = bulan + tahun LIVE (prototipe: "Desember 2026").
     Info lama ("N PC terdaftar · agent versi X") tetap terlihat di
     sub "Daftar PC" (jumlah PC) dan sub KPI "Perlu pembaruan"
     (versi terbaru) + kolom Agent. */
  $("paMeta").textContent = MONTH_LONG.format(new Date());
  renderKpis();
  renderTable();
}

/* ---------- Polling ---------- */
async function refresh() {
  if (pollInFlight) return;
  pollInFlight = true;
  try { await refreshInner(); } finally { pollInFlight = false; }
}
async function fetchJSON(path) {
  const r = await fetch(path, { cache: "no-store", headers: { Accept: "application/json" } });
  if (r.status === 401) {
    try { location.href = "/login"; } catch (e) { /* lingkungan tanpa location */ }
    const err = new Error(path + " -> 401");
    err.status = 401;
    throw err;
  }
  if (!r.ok) throw new Error(path + " -> " + r.status);
  return r.json();
}
async function refreshInner() {
  let data;
  try {
    data = await fetchJSON("/clients/agents");
  } catch (e) {
    if (e && e.status === 401) return;
    onPollError("Server tidak terjangkau — menampilkan data terakhir.");
    return;
  }
  if (!Array.isArray(data)) {
    onPollError("Respons server bukan daftar — menampilkan data terakhir.");
    return;
  }
  rows = data;
  try {
    if (!rules || Date.now() - rulesAt > 5 * 60 * 1000) {
      try { rules = await fetchJSON("/rules"); rulesAt = Date.now(); }
      catch (e) { rules = null; }
    }
    const date = wibDate();
    const newLive = {};
    const newTimelines = {};
    await Promise.all(rows.filter((r) => r.enrolled).map(async (r) => {
      try { newLive[r.client_id] = await fetchJSON("/clients/" + encodeURIComponent(r.client_id) + "/live"); }
      catch (e) { /* tidak ada live state untuk client ini */ }
      try { newTimelines[r.client_id] = await fetchJSON("/clients/" + encodeURIComponent(r.client_id) + "/timeline?date=" + date); }
      catch (e) { newTimelines[r.client_id] = []; }
    }));
    live = newLive;
    todayTimelines = newTimelines;
  } catch (e) {
    if (e && e.status === 401) return;
    /* /live + timeline gagal tapi /clients/agents berhasil: tetap tampilkan
       tabel dengan status fallback (interval terakhir), bukan kosong. */
  }
  lastOkAt = new Date();
  errBanner.hidden = true;
  render();
}

function onPollError(message) { if (window.WorkPulseCsrf && window.WorkPulseCsrf.isLeaving && window.WorkPulseCsrf.isLeaving()) return;
  $("errText").textContent = message;
  errBanner.hidden = false;
}

function startPolling() {
  if (pollTimer !== null) return;
  pollTimer = setInterval(() => {
    if (typeof window.wpPollVisible === "function" && !window.wpPollVisible()) return;
    refresh();
  }, POLL_MS);
}

$("btnRetry").addEventListener("click", () => { refresh(); });

/* Panel "Filter PC": cari nama (input) + pilih status (select).
   Hanya memfilter ulang tabel (renderTable); tidak mengambil ulang
   data dari server. */
const searchPcEl = $("searchPc");
if (searchPcEl) searchPcEl.addEventListener("input", () => {
  searchText = searchPcEl.value || "";
  renderTable();
});
const statusSelectEl = $("statusSelect");
if (statusSelectEl) statusSelectEl.addEventListener("change", () => {
  statusFilter = ["all", "active", "idle", "off"].includes(statusSelectEl.value) ? statusSelectEl.value : "all";
  renderTable();
});

/* Hapus koneksi PC : tombol di tiap baris Daftar PC
   + modal konfirmasi (hapus-pc.js); refresh daftar lewat refresh() sesudah
   hapus berhasil. */
if (window.WorkPulseHapusPc) window.WorkPulseHapusPc.init({ tableBodyId: "agentsBody", msgId: "paFormMsg", refresh: refresh });

refresh();
startPolling();
