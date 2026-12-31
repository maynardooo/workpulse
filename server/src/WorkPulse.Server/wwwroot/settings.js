/* WorkPulse — Settings .
   Aturan kategori, akun admin, data (CSV/cetak), Belum diatur, dan
   Catatan perubahan. Satu layar 1920x1080 (responsif ke 1366x768 dan
   HP 390x844, satu kolom + menu bawah). Daftar panjang scroll di dalam
   panelnya; judul jendela TIDAK tampil di ringkasan (aturan 5).
   Pola fetch/drawer/logout mengikuti app.js/laporan.js (apiFetch 401 ->
   /login, 403 -> bersihkan token CSRF + pesan jelas). Semua string dari
   server di-escape sebelum masuk innerHTML. Kata sandi tidak pernah
   masuk console/log. */
"use strict";

/* ---------- util ---------- */
function $(id) { return document.getElementById(id); }
function esc(s) {
  return String(s ?? "").replace(/[&<>"']/g, (c) => ({
    "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;",
  }[c]));
}
function setMsg(el, text, isErr) {
  el.textContent = text || "";
  el.classList.toggle("err", !!isErr);
  el.classList.toggle("ok", !isErr && !!text);
}

const els = {
  sidebar: $("sidebar"),
  menuBtn: $("menuBtn"),
  backdrop: $("backdrop"),
};

/* ---------- state ---------- */
const state = {
  loading: false,
  rules: null,      /* dokumen GET /rules */
  inventory: null,  /* GET /inventory */
  accounts: [],     /* GET /admin/accounts */
  audit: [],        /* GET /admin/audit */
  me: undefined,    /* username sesi (null = sesi legacy) */
  meta: null,       /* GET /admin/settings-meta */
};

/* ---------- fetch (pola app.js/laporan.js) ---------- */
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
  const r = await apiFetch(path, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(body),
  });
  if (!r.ok) {
    const data = await r.json().catch(() => ({}));
    const err = new Error((data && data.error) || (path + " -> " + r.status));
    err.status = r.status;
    throw err;
  }
  return r.json();
}

/* ---------- kategori ---------- */
/* Label + bentuk dot . "Belum diatur"
   bukan kategori tersimpan — itu ketiadaan aturan. */
function categoryInfo(category) {
  switch (category) {
    case "kerja": return { label: "Produktif", dot: "aktif" };
    case "rapat": return { label: "Rapat", dot: "aktif" };
    case "pelatihan": return { label: "Pelatihan", dot: "aktif" };
    case "non-kerja": return { label: "Tidak produktif", dot: "idle" };
    case "netral": return { label: "Netral", dot: "netral" };
    case "media": return { label: "Media", dot: "media" };
    default: return { label: "Belum diatur", dot: "mati" };
  }
}
/* Kind untuk nama ketik manual: .exe -> app, mengandung titik -> domain,
   sisanya app. Keterbatasan: "excel" tidak cocok dengan "excel.exe" —
   alur "Atur" dari inventaris memakai nama exe asli (tepat). Aturan title
   tidak bisa dibuat lewat form ini (tidak ada pemilih kind di prototipe)
   — tetap bisa lewat API /rules. */
function detectKind(name) {
  const n = name.trim().toLowerCase();
  if (n.endsWith(".exe")) return "app";
  if (n.includes(".")) return "domain";
  return "app";
}
function allRules() {
  const doc = state.rules;
  if (!doc) return [];
  const out = [];
  (doc.appRules || []).forEach((r) => out.push({ kind: "app", pattern: r.app, category: r.category }));
  (doc.domainRules || []).forEach((r) => out.push({ kind: "domain", pattern: r.domain, category: r.category }));
  (doc.titleRules || []).forEach((r) => out.push({ kind: "title", pattern: r.contains, category: r.category }));
  return out;
}
function findRule(kind, pattern) {
  const p = pattern.trim().toLowerCase();
  return allRules().find((r) => r.kind === kind && r.pattern.toLowerCase() === p) || null;
}
/* Aplikasi inventaris tanpa aturan app, urut paling sering muncul.
   Judul contoh TIDAK dipakai/ditampilkan (aturan 5). */
function uncategorizedApps() {
  if (!state.inventory) return [];
  const ruled = new Set(allRules().filter((r) => r.kind === "app").map((r) => r.pattern.toLowerCase()));
  return (state.inventory.all || [])
    .filter((a) => a.app && a.app.trim() && !ruled.has(a.app.toLowerCase()))
    .sort((a, b) => b.intervals - a.intervals);
}

/* ---------- waktu WIB relatif (Catatan perubahan) ---------- */
function formatWhen(iso) {
  const d = new Date(iso);
  if (isNaN(d.getTime())) return "—";
  const now = new Date();
  const fmtDate = new Intl.DateTimeFormat("id-ID", { timeZone: "Asia/Jakarta", day: "2-digit", month: "2-digit", year: "numeric" });
  const fmtTime = new Intl.DateTimeFormat("id-ID", { timeZone: "Asia/Jakarta", hour: "2-digit", minute: "2-digit", hour12: false });
  const fmtDay = new Intl.DateTimeFormat("id-ID", { timeZone: "Asia/Jakarta", weekday: "long" });
  const time = fmtTime.format(d).replace(":", ".");
  const whenDate = fmtDate.format(d);
  if (whenDate === fmtDate.format(now)) return "Hari ini " + time;
  const yesterday = new Date(now.getTime() - 24 * 60 * 60 * 1000);
  if (whenDate === fmtDate.format(yesterday)) return "Kemarin " + time;
  if (now.getTime() - d.getTime() < 7 * 24 * 60 * 60 * 1000) return fmtDay.format(d) + " " + time;
  return whenDate + " " + time;
}

/* ---------- render ---------- */
/* Pencarian aturan : menyaring baris
   menurut nama aplikasi/situs; renderRules() menghormatinya setiap kali
   dirender ulang, jadi filter tetap saat data dimuat ulang. */
function ruleQuery() {
  const el = $("ruleSearch");
  return el ? el.value.trim().toLowerCase() : "";
}
function renderRules() {
  const q = ruleQuery();
  const rows = allRules().filter((r) => !q || r.pattern.toLowerCase().includes(q));
  const unruled = uncategorizedApps().filter((a) => !q || (a.app || "").toLowerCase().includes(q));
  const body = $("rulesBody");
  if (!rows.length && !unruled.length) {
    body.innerHTML = q
      ? '<tr><td colspan="3"><div class="empty">Tidak ada aturan yang cocok dengan pencarian.</div></td></tr>'
      : '<tr><td colspan="3"><div class="empty">Belum ada aturan maupun aplikasi tercatat.</div></td></tr>';
    return;
  }
  let html = "";
  rows.forEach((r) => {
    const info = categoryInfo(r.category);
    html += "<tr><td><b class=\"app-name\" title=\"" + esc(r.pattern) + "\">" + esc(r.pattern) + "</b></td>"
      + '<td><span class="dot ' + info.dot + '"></span>' + esc(info.label) + "</td>"
      + '<td class="num"><button class="btn-link" type="button" data-edit-kind="' + esc(r.kind) + '" data-edit-pattern="' + esc(r.pattern) + '">Ubah</button></td></tr>';
  });
  unruled.forEach((a) => {
    html += "<tr><td><b class=\"app-name\" title=\"" + esc(a.app) + "\">" + esc(a.app) + "</b></td>"
      + '<td><span class="dot mati"></span>Belum diatur</td>'
      + '<td class="num"><button class="btn-link" type="button" data-set-app="' + esc(a.app) + '">Atur</button></td></tr>';
  });
  body.innerHTML = html;
}

function renderUncategorized() {
  const list = uncategorizedApps();
  const body = $("uncategorizedBody");
  if (!list.length) {
    body.innerHTML = '<tr><td colspan="3"><div class="empty">Semua aplikasi sudah punya kategori.</div></td></tr>';
    return;
  }
  body.innerHTML = list.map((a) =>
    "<tr><td><b class=\"app-name\" title=\"" + esc(a.app) + "\">" + esc(a.app) + "</b></td>"
    + '<td class="num">' + esc(a.intervals) + " kali</td>"
    + '<td class="num"><button class="btn-link" type="button" data-set-app="' + esc(a.app) + '">Atur</button></td></tr>'
  ).join("");
}

function isMainAdminAccount(a) {
  /* Penanda backend: is_main_admin di GET /admin/accounts. Bila field itu
     tidak ada sama sekali (server lama), pakai konvensi lama akun
     default "admin" supaya badge tidak hilang. */
  if (a && "is_main_admin" in a) return !!a.is_main_admin;
  return !!a && a.username === "admin";
}
function renderAccounts() {
  const body = $("accountsBody");
  /* Kontrak backend Akun Admin:
     - GET /admin/accounts: username + is_main_admin (+ created_at).
     - POST /admin/accounts/rename {username, new_username}; mengganti
       nama akun sendiri membalas requires_relogin.
     - POST /admin/accounts/set-main {username, current_password};
       hanya Admin utama saat ini.
     - POST /admin/accounts/reset-password hanya Admin utama; akun
       sendiri ganti lewat change-password (kata sandi saat ini). */
  const isLegacy = state.me === null;
  $("legacyHint").hidden = !isLegacy;
  const meName = (!isLegacy && state.me) ? String(state.me).toLowerCase() : null;
  const hasAdminAccount = state.accounts.some((a) => String(a.username).toLowerCase() === "admin");
  const legacyVirtual = isLegacy && !hasAdminAccount;
  /* Tepat satu Admin utama yang tampil. Sesi legacy: baris virtual
     "admin" adalah utama, jadi akun asli tidak ikut dibadge walau
     backend menandai akun pertama is_main_admin. Bila backend
     menandai lebih dari satu, pilih satu: akun sendiri, lalu
     "admin", lalu yang pertama. */
  let primaryName = null;
  if (!legacyVirtual) {
    const candidates = state.accounts.filter((a) => isMainAdminAccount(a));
    const chosen = candidates.find((a) => meName && String(a.username).toLowerCase() === meName)
      || candidates.find((a) => String(a.username).toLowerCase() === "admin")
      || candidates[0] || null;
    primaryName = chosen ? String(chosen.username).toLowerCase() : null;
  }
  const iAmPrimary = !!primaryName && !!meName && primaryName === meName;
  const sorted = [...state.accounts].sort((a, b) =>
    ((primaryName && String(b.username).toLowerCase() === primaryName) ? 1 : 0)
    - ((primaryName && String(a.username).toLowerCase() === primaryName) ? 1 : 0));
  const onlyOne = state.accounts.length === 1 && !isLegacy;
  const note = $("akunLastNote");
  if (note) note.hidden = !onlyOne;
  let rows = "";
  /* Sesi legacy = akun virtual "admin". Bila akun admin asli sudah ada,
     jangan tampilkan baris virtual dobel — tag Anda + Ganti kata sandi
     (migrasi) menempel di baris aslinya di bawah. */
  if (legacyVirtual) {
    rows += '<tr><td><span class="akun-name"><b>admin</b>'
      + '<span class="akun-badge">Admin utama</span>'
      + '<span class="akun-badge akun-badge-me">Anda</span></span></td><td class="num">'
      + '<span class="akun-row-actions">'
      + '<button class="btn-link" type="button" data-pw-user="admin" data-pw-mode="change">Ganti kata sandi</button>'
      + "</span></td></tr>";
  }
  rows += sorted.map((a) => {
    const isPrimary = !!primaryName && String(a.username).toLowerCase() === primaryName;
    const isMe = (!!meName && String(a.username).toLowerCase() === meName)
      || (isLegacy && String(a.username).toLowerCase() === "admin");
    const del = onlyOne
      ? '<button class="btn-link btn-danger" type="button" disabled aria-describedby="akunLastNote" title="Admin terakhir tidak bisa dihapus agar tidak kehilangan akses ke dashboard">Hapus</button>'
      : isPrimary
        ? '<button class="btn-link btn-danger" type="button" disabled aria-label="Hapus (admin utama tidak bisa dihapus; jadikan akun lain admin utama dulu)" title="Admin utama tidak bisa dihapus. Jadikan akun lain admin utama dulu.">Hapus</button>'
        : '<button class="btn-link btn-danger" type="button" data-del-user="' + esc(a.username) + '">Hapus</button>';
    const primaryBtn = (!isPrimary && iAmPrimary)
      ? '<button class="btn-link" type="button" data-primary-user="' + esc(a.username) + '">Jadikan admin utama</button>'
      : "";
    const renameBtn = (iAmPrimary || (isMe && !isLegacy))
      ? '<button class="btn-link" type="button" data-rename-user="' + esc(a.username) + '">Ubah nama</button>'
      : "";
    /* Kata sandi: akun sendiri = ganti (kata sandi saat ini); akun lain
       = reset, hanya tampil untuk Admin utama. */
    const pwBtn = isMe
      ? '<button class="btn-link" type="button" data-pw-user="' + esc(a.username) + '" data-pw-mode="change">Ganti kata sandi</button>'
      : iAmPrimary
        ? '<button class="btn-link" type="button" data-pw-user="' + esc(a.username) + '" data-pw-mode="reset">Reset kata sandi</button>'
        : "";
    return '<tr><td><span class="akun-name"><b>' + esc(a.username) + "</b>"
      + (isPrimary ? '<span class="akun-badge">Admin utama</span>' : "")
      + (isMe ? '<span class="akun-badge akun-badge-me">Anda</span>' : "")
      + '</span></td><td class="num"><span class="akun-row-actions">'
      + primaryBtn + renameBtn + pwBtn
      + del + "</span></td></tr>";
  }).join("");
  body.innerHTML = rows || '<tr><td colspan="2"><div class="empty">Belum ada akun admin.</div></td></tr>';
}

function renderAudit() {
  const body = $("auditBody");
  if (!state.audit.length) {
    body.innerHTML = '<tr><td colspan="2"><div class="empty">Belum ada perubahan tercatat.</div></td></tr>';
    return;
  }
  body.innerHTML = state.audit.map((e) =>
    "<tr><td>" + esc(e.actor + " " + e.action) + '</td><td class="num">' + esc(formatWhen(e.created_at)) + "</td></tr>"
  ).join("");
}

function renderAll() {
  renderRules();
  renderUncategorized();
  renderAccounts();
  renderAudit();
}

/* ---------- load ---------- */
function showBanner(text) { if (window.WorkPulseCsrf && window.WorkPulseCsrf.isLeaving && window.WorkPulseCsrf.isLeaving()) return;
  $("settingsBannerText").textContent = text;
  $("settingsBanner").hidden = false;
}
function hideBanner() { $("settingsBanner").hidden = true; }

async function loadAll() {
  if (state.loading) return;
  state.loading = true;
  try {
    if (window.WorkPulseCsrf) window.WorkPulseCsrf.ensureToken().catch(() => {});
    const [rules, inventory, accounts, audit, me, meta] = await Promise.all([
      getJSON("/rules"), getJSON("/inventory"), getJSON("/admin/accounts"),
      getJSON("/admin/audit"), getJSON("/admin/me"), getJSON("/admin/settings-meta"),
    ]);
    state.rules = rules;
    state.inventory = inventory;
    state.accounts = accounts.accounts || [];
    state.audit = audit.entries || [];
    state.me = (me && "username" in me) ? me.username : null;
    state.meta = meta;
    if (meta) {
      $("retentionDays").textContent = meta.activity_retention_days + " hari";
      /* Perbaikan final2 (prototipe Settings, 28 Des 2026):
         tulisan "Ringkasan bulanan disimpan 12 bulan" DISEMBUNYIKAN lagi
         sesuai Keputusan 4  — rollup
         bulanan belum ada, jadi teksnya tidak ditampilkan; nilai
         monthly_retention dari GET /admin/settings-meta tidak dipakai
         di UI. Putaran lalu (42dd547) menampilkannya lagi sesuai
         prototipe final; konflik itu kini diputuskan: sembunyikan. */
    }
    renderAll();
    hideBanner();
  } catch (e) {
    if (e && e.status === 401) return; /* apiFetch sudah mengarahkan ke /login */
    showBanner("Server tidak terjangkau. Data tidak dapat dimuat — coba lagi.");
  } finally {
    state.loading = false;
  }
}
async function loadRules() {
  state.rules = await getJSON("/rules");
  state.inventory = await getJSON("/inventory");
  renderRules();
  renderUncategorized();
}
async function loadAccounts() {
  state.accounts = (await getJSON("/admin/accounts")).accounts || [];
  renderAccounts();
}
async function loadAudit() {
  state.audit = (await getJSON("/admin/audit")).entries || [];
  renderAudit();
}

/* ---------- form tambah aturan ---------- */
function fillAddForm(app) {
  $("ruleName").value = app;
  setMsg($("ruleAddMsg"), "", false);
  $("ruleCategory").focus();
}

$("ruleAddForm").addEventListener("submit", async (e) => {
  e.preventDefault();
  const msg = $("ruleAddMsg");
  const name = $("ruleName").value.trim();
  if (!name) { setMsg(msg, "Nama aplikasi atau situs wajib diisi.", true); $("ruleName").focus(); return; }
  const category = $("ruleCategory").value;
  const kind = detectKind(name);
  const existing = findRule(kind, name);
  if (existing) {
    setMsg(msg, "Aturan untuk \"" + name + "\" sudah ada (" + categoryInfo(existing.category).label + "). Ubah lewat tombol \"Ubah\".", true);
    return;
  }
  try {
    await postJSON("/rules", { action: "upsert", kind: kind, pattern: name, category: category });
    $("ruleName").value = "";
    setMsg(msg, "Aturan " + name + " ditambahkan sebagai " + categoryInfo(category).label + ".", false);
    await loadRules();
    await loadAudit();
  } catch (err) {
    setMsg(msg, "Gagal menambah: " + err.message, true);
  }
});

/* ---------- editor ubah kategori (inline) ---------- */
function openRuleEditor(kind, pattern) {
  const rule = findRule(kind, pattern);
  if (!rule) return;
  const ed = $("ruleEditor");
  const cur = rule.category;
  let options = '<option value="kerja">Produktif</option>'
    + '<option value="non-kerja">Tidak produktif</option>'
    + '<option value="belum">Belum diatur</option>';
  if (cur !== "kerja" && cur !== "non-kerja") {
    options = '<option value="' + esc(cur) + '" selected>' + esc(categoryInfo(cur).label) + " (saat ini)</option>" + options;
  }
  ed.innerHTML =
    '<div class="settings-editor-title">Ubah kategori: <b>' + esc(pattern) + "</b> (saat ini " + esc(categoryInfo(cur).label) + ")</div>"
    + '<div class="form"><select id="ruleEditCategory" aria-label="Kategori baru">' + options + "</select>"
    + '<button class="btn btn-ember" type="button" id="ruleEditSave">Simpan</button>'
    + '<button class="btn" type="button" id="ruleEditCancel">Batal</button></div>'
    + '<div class="settings-msg" id="ruleEditMsg" role="status"></div>';
  ed.hidden = false;
  if (cur === "kerja" || cur === "non-kerja") $("ruleEditCategory").value = cur;
  $("ruleEditCancel").addEventListener("click", () => { ed.hidden = true; });
  $("ruleEditSave").addEventListener("click", () => saveRuleEdit(kind, pattern));
}

async function saveRuleEdit(kind, pattern) {
  const msg = $("ruleEditMsg");
  const val = $("ruleEditCategory").value;
  const rule = findRule(kind, pattern);
  if (!rule) { setMsg(msg, "Aturan tidak ditemukan — muat ulang halaman.", true); return; }
  if (val === rule.category) { setMsg(msg, "Tidak ada perubahan.", false); return; }
  try {
    if (val === "belum") {
      /* Belum diatur = hapus aturan. */
      if (!confirm("Hapus aturan " + pattern + "? Skor aplikasi ini jadi Belum diatur.")) return;
      await postJSON("/rules", { action: "delete", kind: kind, pattern: pattern });
      $("ruleEditor").hidden = true;
      setMsg($("ruleAddMsg"), "Aturan " + pattern + " dihapus.", false);
    } else {
      const label = categoryInfo(val).label;
      /* Konfirmasi menyebut akibat: skor berubah. */
      if (!confirm("Ubah " + pattern + " jadi " + label + "? Skor hari ini dan seterusnya berubah.")) return;
      await postJSON("/rules", { action: "upsert", kind: kind, pattern: pattern, category: val });
      $("ruleEditor").hidden = true;
      setMsg($("ruleAddMsg"), pattern + " diubah jadi " + label + ".", false);
    }
    await loadRules();
    await loadAudit();
  } catch (err) {
    setMsg(msg, "Gagal: " + err.message, true);
  }
}

/* ---------- akun: buat, ganti/reset kata sandi, hapus ---------- */
$("accountAddForm").addEventListener("submit", async (e) => {
  e.preventDefault();
  const msg = $("accountAddMsg");
  const username = $("accountName").value.trim();
  const password = $("accountPass").value;
  if (!username) { setMsg(msg, "Nama pengguna wajib diisi.", true); return; }
  if (!password || password.length < 8) { setMsg(msg, "Kata sandi minimal 8 karakter.", true); return; }
  try {
    await postJSON("/admin/accounts", { username: username, password: password });
    $("accountName").value = "";
    $("accountPass").value = "";
    setMsg(msg, "Akun admin " + username.toLowerCase() + " ditambahkan.", false);
    await loadAccounts();
    await loadAudit();
  } catch (err) {
    setMsg(msg, "Gagal membuat akun: " + err.message, true);
  }
});

function openPasswordEditor(username, mode) {
  const ed = $("passwordEditor");
  const isChange = mode === "change";
  ed.innerHTML =
    '<div class="settings-editor-title">' + (isChange ? "Ganti kata sandi" : "Reset kata sandi") + ": <b>" + esc(username) + "</b></div>"
    + '<div class="form settings-form-col">'
    + (isChange ? '<input id="pwCurrent" type="password" aria-label="Kata sandi saat ini" placeholder="Kata sandi saat ini" autocomplete="current-password">' : "")
    + '<input id="pwNew" type="password" aria-label="Kata sandi baru" placeholder="Kata sandi baru (min. 8 karakter)" autocomplete="new-password">'
    + '<input id="pwConfirm" type="password" aria-label="Ulangi kata sandi baru" placeholder="Ulangi kata sandi baru" autocomplete="new-password">'
    + '<button class="btn btn-ember" type="button" id="pwSave">Simpan</button>'
    + '<button class="btn" type="button" id="pwCancel">Batal</button></div>'
    + '<div class="settings-msg" id="pwMsg" role="status"></div>';
  ed.hidden = false;
  $("pwCancel").addEventListener("click", () => { ed.hidden = true; });
  $("pwSave").addEventListener("click", () => savePassword(username, mode));
  const first = isChange ? $("pwCurrent") : $("pwNew");
  if (first) first.focus();
}

async function savePassword(username, mode) {
  const msg = $("pwMsg");
  const nw = $("pwNew").value;
  const cf = $("pwConfirm").value;
  if (!nw || nw.length < 8) { setMsg(msg, "Kata sandi baru minimal 8 karakter.", true); return; }
  if (nw !== cf) { setMsg(msg, "Ulangi kata sandi baru tidak sama.", true); return; }
  try {
    if (mode === "change") {
      const cur = $("pwCurrent").value;
      if (!cur) { setMsg(msg, "Kata sandi saat ini wajib diisi.", true); return; }
      /* Sesi legacy: username dipakai sebagai target migrasi (default
         "admin"); sesi DB: username di body diabaikan, yang diubah hanya
         akun sesi sendiri. Sesi akun itu dicabut — login ulang. */
      await postJSON("/admin/account/change-password", { current_password: cur, new_password: nw, username: username });
      $("passwordEditor").hidden = true;
      setMsg($("accountAddMsg"), "Kata sandi diganti. Silakan login ulang.", false);
      setTimeout(() => { try { location.href = "/login"; } catch (e) { /* lingkungan tanpa location */ } }, 1500);
    } else {
      await postJSON("/admin/accounts/reset-password", { username: username, new_password: nw });
      $("passwordEditor").hidden = true;
      setMsg($("accountAddMsg"), "Kata sandi akun " + username + " direset.", false);
      await loadAccounts();
      await loadAudit();
    }
  } catch (err) {
    setMsg(msg, "Gagal: " + err.message, true);
  }
}

function openRenameEditor(username) {
  const ed = $("passwordEditor");
  const isMe = !!state.me && String(username).toLowerCase() === String(state.me).toLowerCase();
  ed.innerHTML =
    '<div class="settings-editor-title">Ubah nama pengguna: <b>' + esc(username) + "</b></div>"
    + (isMe ? '<p class="sub">Ini akun Anda. Setelah nama diganti, Anda harus login ulang dengan nama baru.</p>' : "")
    + '<div class="form settings-form-col">'
    + '<input id="renameNew" aria-label="Nama pengguna baru" placeholder="Nama pengguna baru" autocomplete="off" value="' + esc(username) + '">'
    + '<button class="btn btn-ember" type="button" id="renameSave">Simpan</button>'
    + '<button class="btn" type="button" id="renameCancel">Batal</button></div>'
    + '<div class="settings-msg" id="renameMsg" role="status"></div>';
  ed.hidden = false;
  $("renameCancel").addEventListener("click", () => { ed.hidden = true; });
  $("renameSave").addEventListener("click", () => saveRename(username));
  const input = $("renameNew");
  if (input) { input.focus(); input.select(); }
}

async function saveRename(username) {
  const msg = $("renameMsg");
  const newUsername = $("renameNew").value.trim();
  if (!newUsername) { setMsg(msg, "Nama pengguna baru wajib diisi.", true); return; }
  if (newUsername.toLowerCase() === String(username).toLowerCase()) {
    setMsg(msg, "Tidak ada perubahan.", false);
    return;
  }
  try {
    const res = await postJSON("/admin/accounts/rename", { username: username, new_username: newUsername });
    $("passwordEditor").hidden = true;
    const shown = (res && res.username) || newUsername.toLowerCase();
    if (res && res.requires_relogin) {
      setMsg($("accountAddMsg"), "Nama pengguna diganti jadi " + shown + ". Silakan login ulang dengan nama baru.", false);
      setTimeout(() => { try { location.href = "/login"; } catch (e) { /* lingkungan tanpa location */ } }, 1500);
      return;
    }
    setMsg($("accountAddMsg"), "Nama pengguna " + username + " diganti jadi " + shown + ".", false);
    await loadAccounts();
    await loadAudit();
  } catch (err) {
    setMsg(msg, "Gagal: " + err.message, true);
  }
}

function openSetMainEditor(username) {
  const ed = $("passwordEditor");
  ed.innerHTML =
    '<div class="settings-editor-title">Jadikan admin utama: <b>' + esc(username) + "</b></div>"
    + '<p class="sub">Akun ini jadi admin utama dan akun Anda tidak lagi admin utama. Masukkan kata sandi Anda saat ini untuk memastikan.</p>'
    + '<div class="form settings-form-col">'
    + '<input id="setMainPw" type="password" aria-label="Kata sandi Anda saat ini" placeholder="Kata sandi Anda saat ini" autocomplete="current-password">'
    + '<button class="btn btn-ember" type="button" id="setMainSave">Jadikan admin utama</button>'
    + '<button class="btn" type="button" id="setMainCancel">Batal</button></div>'
    + '<div class="settings-msg" id="setMainMsg" role="status"></div>';
  ed.hidden = false;
  $("setMainCancel").addEventListener("click", () => { ed.hidden = true; });
  $("setMainSave").addEventListener("click", () => saveSetMain(username));
  const input = $("setMainPw");
  if (input) input.focus();
}

async function saveSetMain(username) {
  const msg = $("setMainMsg");
  const currentPassword = $("setMainPw").value;
  if (!currentPassword) { setMsg(msg, "Kata sandi Anda saat ini wajib diisi.", true); return; }
  try {
    await postJSON("/admin/accounts/set-main", { username: username, current_password: currentPassword });
    $("passwordEditor").hidden = true;
    setMsg($("accountAddMsg"), username + " sekarang admin utama.", false);
    await loadAccounts();
    await loadAudit();
  } catch (err) {
    setMsg(msg, "Gagal: " + err.message, true);
  }
}

async function deleteAccount(username) {
  if (!confirm("Hapus akun \"" + username + "\"? Akun ini tidak bisa lagi membuka dashboard, dan tindakan ini tidak bisa dibatalkan.")) return;
  try {
    await postJSON("/admin/accounts/delete", { username: username });
    setMsg($("accountAddMsg"), "Akun " + username + " dihapus.", false);
    await loadAccounts();
    await loadAudit();
  } catch (err) {
    setMsg($("accountAddMsg"), "Gagal menghapus: " + err.message, true);
  }
}

/* ---------- data: CSV + cetak ---------- */
async function downloadCsv() {
  const msg = $("dataMsg");
  try {
    const r = await apiFetch("/admin/export.csv");
    if (!r.ok) throw new Error("/admin/export.csv -> " + r.status);
    const blob = await r.blob();
    const cd = r.headers.get("Content-Disposition") || "";
    const m = /filename="?([^";]+)"?/.exec(cd);
    const name = (m && m[1]) || "workpulse-aktivitas.csv";
    const url = URL.createObjectURL(blob);
    const a = document.createElement("a");
    a.href = url;
    a.download = name;
    a.click();
    setTimeout(() => URL.revokeObjectURL(url), 5000);
    setMsg(msg, "CSV diunduh dan dicatat di Catatan perubahan.", false);
    await loadAudit();
  } catch (err) {
    setMsg(msg, "Unduhan gagal: " + err.message, true);
  }
}

async function printReport() {
  const msg = $("dataMsg");
  try {
    /* Catat dulu; bila gagal, JANGAN cetak (catatan harus bisa dipercaya). */
    await postJSON("/admin/record-print", {});
    window.print();
  } catch (err) {
    setMsg(msg, "Gagal mencatat: " + err.message + " — laporan tidak dicetak.", true);
  }
}

/* ---------- delegasi klik (baris tabel dirender dinamis) ---------- */
document.addEventListener("click", (e) => {
  const t = e.target.closest("button[data-set-app], button[data-edit-kind], button[data-pw-user], button[data-del-user], button[data-primary-user], button[data-rename-user]");
  if (!t) return;
  if (t.dataset.setApp) fillAddForm(t.dataset.setApp);
  else if (t.dataset.editKind) openRuleEditor(t.dataset.editKind, t.dataset.editPattern);
  else if (t.dataset.pwUser) openPasswordEditor(t.dataset.pwUser, t.dataset.pwMode);
  else if (t.dataset.delUser) deleteAccount(t.dataset.delUser);
  else if (t.dataset.primaryUser) openSetMainEditor(t.dataset.primaryUser);
  else if (t.dataset.renameUser) openRenameEditor(t.dataset.renameUser);
});

/* Nama aplikasi panjang di HP: ketuk untuk melihat nama penuh (ellipsis).
   Di desktop nama tidak terpotong, jadi ketukan tidak mengubah tampilan. */
document.addEventListener("click", (e) => {
  const t = e.target.closest(".app-name");
  if (t) t.classList.toggle("expanded");
});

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
$("btnRetry").addEventListener("click", () => { loadAll(); });
$("btnDownloadCsv").addEventListener("click", downloadCsv);
$("btnPrint").addEventListener("click", printReport);
const ruleSearch = $("ruleSearch");
if (ruleSearch) ruleSearch.addEventListener("input", () => { renderRules(); });

loadAll();
