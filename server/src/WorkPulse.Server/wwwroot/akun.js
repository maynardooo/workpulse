/* WorkPulse — Akun Admin (Fase 2.9).
   Mandiri (tidak bergantung pada internals app.js): memakai
   WorkPulseCsrf.ensureToken() untuk token CSRF dan fetch biasa.
   - GET /admin/accounts → daftar akun (tanpa hash).
   - POST /admin/account/change-password → ganti kata sandi sendiri;
     sukses mencabut sesi sendiri (requires_relogin) → ke /login.
   - POST /admin/accounts → buat akun baru (409 bila nama sudah ada).
   - GET /admin/tokens → daftar client terdaftar (+ nama PC hasil pairing).
   - POST /admin/tokens/rotate → token baru, ditampilkan SEKALI.
   - POST /admin/tokens/revoke → cabut token (client langsung ditolak).
   - Enrollment PC baru lewat kode pairing 6 digit : POST /admin/pairing/issue → sesi 5 menit, kode ganti tiap
     30 detik; GET /admin/pairing/{nama} → kode saat ini + hitung mundur;
     POST /admin/pairing/close → batalkan sesi. PC tujuan menukar kode
     dengan token panjang lewat POST /pairing/verify (tanpa sesi admin).
     Token panjang tidak lagi diterbitkan dari UI ini.
   401 → sesi habis → ke /login. 403 CSRF → token dibuang, pesan jelas.
   Token/kata sandi TIDAK pernah ditulis ke console atau localStorage. */
"use strict";

(function () {
  var $ = function (id) { return document.getElementById(id); };
  /* Kartu Akun Admin dihapus dari Dashboard ; token enrollment (#tokenCard) PINDAH
     dari Dashboard ke panel Akun Admin di Settings . Terima keduanya supaya skrip tetap jalan
     di halaman mana pun yang memuat salah satunya. */
  var akunCard = $("akunCard") || $("tokenCard");
  if (!akunCard) return; /* halaman lain tanpa kartu akun/token */

  function goLogin() {
    try { location.href = "/login"; } catch (e) { /* tanpa location */ }
  }

  function setMsg(el, text, ok) {
    if (!el) return;
    el.textContent = text || "";
    el.classList.toggle("ok", !!ok);
    el.classList.toggle("err", !!text && !ok);
  }

  async function api(path, method, body) {
    var token = await window.WorkPulseCsrf.ensureToken();
    var init = {
      method: method || "GET",
      headers: { "X-CSRF-Token": token, "Content-Type": "application/json" },
      cache: "no-store",
    };
    if (body !== undefined) init.body = JSON.stringify(body);
    var r = await fetch(path, init);
    if (r.status === 401) { goLogin(); throw new Error("sesi habis"); }
    var data = await r.json().catch(function () { return {}; });
    if (r.status === 403) {
      window.WorkPulseCsrf.clear();
      throw new Error(window.WorkPulseCsrf.forbiddenMessage());
    }
    if (!r.ok) throw new Error((data && (data.error || data.code)) || ("HTTP " + r.status));
    return data;
  }

  function esc(s) {
    return String(s == null ? "" : s).replace(/[&<>"']/g, function (c) {
      return { "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c];
    });
  }

  /* ---- Daftar akun ---- */
  async function loadAccounts() {
    var list = $("akunList");
    if (!list) return; /* Dashboard baru: daftar akun pindah ke Settings */
    try {
      var data = await api("/admin/accounts");
      var accounts = (data && data.accounts) || [];
      if (!accounts.length) {
        list.innerHTML = '<div class="empty">Belum ada akun ber-hash salted — login masih memakai kata sandi lama (env). Ganti kata sandi di atas untuk bermigrasi.</div>';
        return;
      }
      list.innerHTML = accounts.map(function (a) {
        return '<div class="akun-row"><b>' + esc(a.username) + '</b>' +
          '<span class="akun-meta">dibuat ' + esc(a.created_at || "—") + '</span></div>';
      }).join("");
    } catch (e) {
      list.innerHTML = '<div class="empty">Gagal memuat akun: ' + esc(e.message) + '</div>';
    }
  }

  /* ---- Daftar token ---- */
  async function loadTokens() {
    var list = $("akunTokenList");
    if (!list) return;
    try {
      var data = await api("/admin/tokens");
      var clients = (data && data.clients) || [];
      if (!clients.length) {
        list.innerHTML = '<div class="empty">Belum ada client terdaftar.</div>';
        return;
      }
      var names = {};
      ((data && data.names) || []).forEach(function (n) { names[n.client_id] = n.pc_name; });
      list.innerHTML = clients.map(function (id) {
        var name = names[id];
        var label = name
          ? '<span class="akun-id"><b>' + esc(name) + '</b><span class="akun-meta">' + esc(id) + "</span></span>"
          : "<b>" + esc(id) + "</b>";
        return '<div class="akun-row">' + label +
          '<span class="akun-actions">' +
          '<button class="btn-export" type="button" data-rotate="' + esc(id) + '">Rotasi token</button>' +
          '<button class="btn-export" type="button" data-revoke="' + esc(id) + '">Cabut</button>' +
          '</span></div>';
      }).join("");
      list.querySelectorAll("[data-rotate]").forEach(function (b) {
        b.addEventListener("click", function () { rotateToken(b.getAttribute("data-rotate")); });
      });
      list.querySelectorAll("[data-revoke]").forEach(function (b) {
        b.addEventListener("click", function () { revokeToken(b.getAttribute("data-revoke")); });
      });
    } catch (e) {
      list.innerHTML = '<div class="empty">Gagal memuat token: ' + esc(e.message) + '</div>';
    }
  }

  async function rotateToken(clientId) {
    var msg = $("akunTokenMsg");
    setMsg(msg, "");
    if (!window.confirm("Rotasi token " + clientId + "? Token lama langsung tidak berlaku — client harus memakai token baru.")) return;
    try {
      var data = await api("/admin/tokens/rotate", "POST", { client_id: clientId });
      $("akunNewTokenClient").textContent = clientId;
      $("akunNewTokenValue").textContent = data.token || "";
      $("akunNewToken").hidden = false;
      setMsg(msg, "Token baru diterbitkan untuk " + clientId + " — salin sekarang, token ini tidak ditampilkan lagi.", true);
    } catch (e) {
      setMsg(msg, "Rotasi gagal: " + e.message, false);
    }
  }

  async function revokeToken(clientId) {
    var msg = $("akunTokenMsg");
    setMsg(msg, "");
    if (!window.confirm("Cabut token " + clientId + "? Client itu langsung ditolak server sampai di-enroll ulang.")) return;
    try {
      await api("/admin/tokens/revoke", "POST", { client_id: clientId });
      setMsg(msg, "Token " + clientId + " dicabut.", true);
      loadTokens();
    } catch (e) {
      setMsg(msg, "Pencabutan gagal: " + e.message, false);
    }
  }

  /* ---- Ganti kata sandi ---- */
  var changeForm = $("akunChangeForm");
  if (changeForm) changeForm.addEventListener("submit", async function (e) {
    e.preventDefault();
    var msg = $("akunChangeMsg");
    var cur = $("akunCurrent").value;
    var next = $("akunNew").value;
    var confirm = $("akunNewConfirm").value;
    if (next !== confirm) { setMsg(msg, "Kata sandi baru tidak sama dengan ulangannya.", false); return; }
    if (next.length < 8) { setMsg(msg, "Kata sandi baru minimal 8 karakter.", false); return; }
    setMsg(msg, "Menyimpan…", true);
    try {
      await api("/admin/account/change-password", "POST", { current_password: cur, new_password: next });
      setMsg(msg, "Kata sandi diganti — sesi ini dicabut, silakan login ulang.", true);
      changeForm.reset();
      setTimeout(goLogin, 1500);
    } catch (err) {
      setMsg(msg, "Gagal mengganti kata sandi: " + err.message, false);
    }
  });

  /* ---- Buat akun ---- */
  var createForm = $("akunCreateForm");
  if (createForm) createForm.addEventListener("submit", async function (e) {
    e.preventDefault();
    var msg = $("akunCreateMsg");
    var username = $("akunNewUser").value.trim().toLowerCase();
    var password = $("akunNewUserPass").value;
    if (password.length < 8) { setMsg(msg, "Kata sandi minimal 8 karakter.", false); return; }
    setMsg(msg, "Membuat akun…", true);
    try {
      var data = await api("/admin/accounts", "POST", { username: username, password: password });
      setMsg(msg, "Akun " + (data.username || username) + " dibuat — sudah bisa login.", true);
      createForm.reset();
      loadAccounts();
    } catch (err) {
      setMsg(msg, "Gagal membuat akun: " + err.message, false);
    }
  });

  /* ---- Salin token ---- */
  var copyBtn = $("akunCopyToken");
  if (copyBtn) copyBtn.addEventListener("click", function () {
    var value = $("akunNewTokenValue").textContent;
    var done = function () { copyBtn.textContent = "Disalin"; setTimeout(function () { copyBtn.textContent = "Salin token"; }, 1500); };
    if (navigator.clipboard && navigator.clipboard.writeText) {
      navigator.clipboard.writeText(value).then(done, function () { fallbackCopy(value); done(); });
    } else { fallbackCopy(value); done(); }
  });
  function fallbackCopy(value) {
    var ta = document.createElement("textarea");
    ta.value = value;
    document.body.appendChild(ta);
    ta.select();
    try { document.execCommand("copy"); } catch (e) { /* abaikan */ }
    document.body.removeChild(ta);
  }

  /* ---- Pairing 6 digit (panel #tokenCard) ---- */
  var pairInput = $("pairPcName");
  var pairCodeEl = $("pairCode");
  var pairMetaEl = $("pairMeta");
  var pairCountdownEl = $("pairCountdown");
  var pairNameTextEl = $("pairPcNameText");
  var pairSession = null; /* { name, secondsLeft } */
  var pairPollTimer = null;
  var pairTickTimer = null;

  function fmtCode(code) {
    code = String(code || "");
    return code.length === 6 ? code.slice(0, 3) + " " + code.slice(3) : code;
  }

  function fmtCountdown(seconds) {
    var s = Math.max(0, seconds | 0);
    return "00:" + (s < 10 ? "0" + s : s);
  }

  function pairStopTimers() {
    if (pairPollTimer) { clearInterval(pairPollTimer); pairPollTimer = null; }
    if (pairTickTimer) { clearInterval(pairTickTimer); pairTickTimer = null; }
  }

  function pairShowSession(name, code, secondsLeft) {
    pairSession = { name: name, secondsLeft: secondsLeft };
    if (pairInput) { pairInput.value = name; pairInput.disabled = true; }
    if (pairCodeEl) { pairCodeEl.textContent = fmtCode(code); pairCodeEl.hidden = false; }
    if (pairMetaEl) pairMetaEl.hidden = false;
    if (pairCountdownEl) pairCountdownEl.textContent = fmtCountdown(secondsLeft);
    if (pairNameTextEl) pairNameTextEl.textContent = name;
  }

  function pairClearSession(keepName) {
    pairStopTimers();
    pairSession = null;
    if (pairInput && !keepName) pairInput.value = "";
    if (pairInput) pairInput.disabled = false;
    if (pairCodeEl) pairCodeEl.hidden = true;
    if (pairMetaEl) pairMetaEl.hidden = true;
  }

  async function pairApiStatus(path, method, body) {
    /* Seperti api() tapi mengembalikan { status, data } tanpa throw —
       dipakai polling supaya 404 (sesi berakhir) bisa dibedakan dari
       galat jaringan/server yang harus ditahan, bukan mematikan sesi. */
    var token = await window.WorkPulseCsrf.ensureToken();
    var init = {
      method: method || "GET",
      headers: { "X-CSRF-Token": token, "Content-Type": "application/json" },
      cache: "no-store",
    };
    if (body !== undefined) init.body = JSON.stringify(body);
    var r = await fetch(path, init);
    if (r.status === 401) { goLogin(); throw new Error("sesi habis"); }
    var data = await r.json().catch(function () { return {}; });
    if (r.status === 403) {
      window.WorkPulseCsrf.clear();
      throw new Error(window.WorkPulseCsrf.forbiddenMessage());
    }
    return { status: r.status, data: data };
  }

  function pairStartTimers() {
    pairStopTimers();
    pairPollTimer = setInterval(pairPoll, 2000); /* data live: polling 2 detik */
    pairTickTimer = setInterval(function () {
      if (!pairSession) return;
      pairSession.secondsLeft = Math.max(0, pairSession.secondsLeft - 1);
      if (pairCountdownEl) pairCountdownEl.textContent = fmtCountdown(pairSession.secondsLeft);
    }, 1000);
  }

  async function pairPoll() {
    if (!pairSession) return;
    var name = pairSession.name;
    try {
      var res = await pairApiStatus("/admin/pairing/" + encodeURIComponent(name));
      if (res.status === 200 && res.data) {
        pairShowSession(name, res.data.code, res.data.seconds_left);
        return;
      }
      if (res.status !== 404) return; /* galat sementara: tahan, coba lagi */
    } catch (e) {
      return; /* jaringan/CSRF: tahan, coba lagi di poll berikut */
    }
    /* Sesi berakhir (ditutup / kedaluwarsa / 3x salah): cek apakah PC
       justru berhasil terdaftar (verify dari PC tujuan menutup sesi). */
    pairStopTimers();
    try {
      var tokens = await api("/admin/tokens");
      var enrolled = ((tokens && tokens.names) || []).some(function (n) { return n.pc_name === name; });
      var msg = $("akunTokenMsg");
      if (enrolled) {
        setMsg(msg, name + " berhasil terdaftar.", true);
        pairClearSession(false);
        loadTokens();
        pairSuggestName();
      } else {
        setMsg(msg, "Sesi pairing " + name + " berakhir — terbitkan lagi.", false);
        pairClearSession(true); /* nama draf dipertahankan */
      }
    } catch (e) {
      pairClearSession(true);
    }
  }

  async function pairSuggestName() {
    if (!pairInput || pairSession) return;
    try {
      var tokens = await api("/admin/tokens");
      var sessions = await api("/admin/pairing");
      var used = {};
      ((tokens && tokens.names) || []).forEach(function (n) { used[n.pc_name] = true; });
      ((sessions && sessions.sessions) || []).forEach(function (s) { used[s.pc_name] = true; });
      var n = 1;
      while (used["PC-" + (n < 10 ? "0" + n : n)]) n++;
      pairInput.value = "PC-" + (n < 10 ? "0" + n : n);
    } catch (e) {
      if (!pairInput.value) pairInput.value = "PC-01";
    }
  }

  async function pairIssue() {
    var msg = $("akunTokenMsg");
    setMsg(msg, "");
    var name = pairInput ? pairInput.value.trim() : "";
    if (!name) { setMsg(msg, "Nama PC wajib diisi.", false); return; }
    try {
      var data = await api("/admin/pairing/issue", "POST", { pc_name: name });
      pairShowSession(data.pc_name, data.code, data.seconds_left);
      pairStartTimers();
      setMsg(msg, "Kode diterbitkan — ketik di " + data.pc_name + " dalam 5 menit.", true);
    } catch (e) {
      setMsg(msg, "Penerbitan kode gagal: " + e.message, false);
    }
  }

  async function pairClose() {
    var msg = $("akunTokenMsg");
    if (!pairSession) { setMsg(msg, "Tidak ada sesi pairing aktif.", false); return; }
    var name = pairSession.name;
    setMsg(msg, "");
    try {
      await api("/admin/pairing/close", "POST", { pc_name: name });
      pairClearSession(false);
      setMsg(msg, "Sesi pairing " + name + " ditutup.", true);
      pairSuggestName();
    } catch (e) {
      setMsg(msg, "Penutupan sesi gagal: " + e.message, false);
    }
  }

  async function pairRotate() {
    /* Rotasi berlaku untuk PC bernama di input: bila sudah terdaftar,
       rotasi token panjangnya (ditampilkan sekali); bila masih sesi
       pairing, terbitkan ulang kode baru; bila belum ada apa-apa,
       minta terbitkan dulu. */
    var msg = $("akunTokenMsg");
    var name = pairInput ? pairInput.value.trim() : "";
    if (!name) { setMsg(msg, "Nama PC wajib diisi.", false); return; }
    setMsg(msg, "");
    try {
      var tokens = await api("/admin/tokens");
      var found = ((tokens && tokens.names) || []).find(function (n) { return n.pc_name === name; });
      if (found) { rotateToken(found.client_id); return; }
      if (pairSession && pairSession.name === name) { pairIssue(); return; }
      setMsg(msg, name + " belum terdaftar — terbitkan token baru dulu.", false);
    } catch (e) {
      setMsg(msg, "Rotasi gagal: " + e.message, false);
    }
  }

  async function pairRevoke() {
    /* Cabut berlaku untuk PC bernama di input: bila sesi pairing aktif,
       tutup sesinya; bila sudah terdaftar, cabut tokennya. */
    var msg = $("akunTokenMsg");
    var name = pairInput ? pairInput.value.trim() : "";
    if (!name) { setMsg(msg, "Nama PC wajib diisi.", false); return; }
    setMsg(msg, "");
    if (pairSession && pairSession.name === name) { pairClose(); return; }
    try {
      var tokens = await api("/admin/tokens");
      var found = ((tokens && tokens.names) || []).find(function (n) { return n.pc_name === name; });
      if (found) { revokeToken(found.client_id); return; }
      setMsg(msg, name + " tidak punya sesi pairing maupun token terdaftar.", false);
    } catch (e) {
      setMsg(msg, "Pencabutan gagal: " + e.message, false);
    }
  }

  async function loadPairing() {
    if (!pairInput) return;
    try {
      var sessions = await api("/admin/pairing");
      var list = (sessions && sessions.sessions) || [];
      if (!list.length) { pairSuggestName(); return; }
      /* Lanjutkan sesi aktif pertama (mis. halaman dimuat ulang setelah
         terbitkan): tampilkan kodenya + lanjutkan polling. */
      var first = list[0];
      var cur = await api("/admin/pairing/" + encodeURIComponent(first.pc_name));
      pairShowSession(first.pc_name, cur.code, cur.seconds_left);
      pairStartTimers();
    } catch (e) {
      pairSuggestName();
    }
  }

  var pairIssueBtn = $("pairIssue");
  if (pairIssueBtn) pairIssueBtn.addEventListener("click", function () { pairIssue(); });
  var pairRotateBtn = $("pairRotate");
  if (pairRotateBtn) pairRotateBtn.addEventListener("click", function () { pairRotate(); });
  var pairRevokeBtn = $("pairRevoke");
  if (pairRevokeBtn) pairRevokeBtn.addEventListener("click", function () { pairRevoke(); });

  loadAccounts();
  loadTokens();
  loadPairing();
})();
