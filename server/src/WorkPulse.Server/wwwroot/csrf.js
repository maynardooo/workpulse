/* WorkPulse — token CSRF (H-D2).
   Satu tempat untuk token CSRF dashboard:
   - diambil dari GET /csrf saat halaman dimuat — BUKAN dari login.html
     (login terjadi di sana dan file itu tidak disentuh; wiring ini tidak
     boleh rusak saat login.html di-redesign nanti),
   - disimpan di MEMORI saja, bukan localStorage/sessionStorage: token ini
     terikat pada cookie sesi HttpOnly dan tidak boleh bertahan melewati
     sesi browser,
   - dikirim sebagai header X-CSRF-Token pada semua POST state-changing.
   Bila GET /csrf 401 → sesi tidak valid → alur login seperti biasa
   (redirect ke /login). */
"use strict";

window.WorkPulseCsrf = (function () {
  let token = null;
  let inflight = null;
  /* Sekali jalan (fix8): klik ganda pada Keluar tidak boleh mengulang
     POST dan mengatur ulang timer animasi. Dideklarasi di sini (bukan
     di bawah, dekat logout) supaya fetchToken di bawah boleh membacanya
     tanpa zona-mati temporal. */
  let leaving = false;

  async function fetchToken() {
    const r = await fetch("/csrf", { cache: "no-store" });
    if (r.status === 401) {
      /* Selama logout (fix8) JANGAN mengarahkan dari sini: sesi memang
         sudah habis/dicabut, dan logout() harus tetap menjalankan
         animasi keluar + menandai wp-from-logout sebelum navigasi.
         Di luar logout, perilaku lama dipertahankan. */
      if (!leaving) {
        try { location.href = "/login"; } catch (e) { /* lingkungan tanpa location */ }
      }
      const err = new Error("/csrf -> 401");
      err.status = 401;
      throw err;
    }
    if (!r.ok) throw new Error("/csrf -> " + r.status);
    const data = await r.json().catch(() => ({}));
    if (!data || typeof data.csrfToken !== "string" || data.csrfToken === "") {
      throw new Error("/csrf: respons tidak membawa csrfToken");
    }
    token = data.csrfToken;
    return token;
  }

  /* Token yang sudah ada dipakai lagi; bila belum ada, ambil sekali —
     pemanggilan bersamaan berbagi satu request yang sama (inflight). */
  function ensureToken() {
    if (token) return Promise.resolve(token);
    if (!inflight) {
      inflight = fetchToken().finally(() => { inflight = null; });
    }
    return inflight;
  }

  /* Buang token dari memori — dipakai saat server menolaknya (403):
     token berikutnya diambil ulang dari /csrf. */
  function clear() { token = null; }

  /* Pesan 403 CSRF yang jelas, dipakai semua halaman. */
  function forbiddenMessage() {
    return "Sesi login kedaluwarsa (token keamanan tidak valid) — silakan login ulang.";
  }

  /* Bfcache (fix8-C): header no-store saja TIDAK menjamin semua browser
     membuang salinan halaman (MDN: no-store hanya "may" mengecualikan
     halaman dari bfcache; Chrome kini memulihkan sebagian halaman
     no-store bila cookie tidak berubah di antaranya). Bila halaman
     dipulihkan dari bfcache (tombol kembali setelah logout), validasi
     ulang sesi ke /csrf: 401 → ke /login (fetchToken sudah mengarahkan);
     sesi masih hidup → biarkan halaman apa adanya, tanpa reload —
     bfcache tetap berguna saat masih login. csrf.js dimuat ketiga
     halaman lindung (index/laporan/pc-agent), jadi satu handler ini
     menutup ketiganya tanpa duplikasi per halaman. */
  if (typeof window !== "undefined" && window.addEventListener) {
    window.addEventListener("pageshow", function (event) {
      if (!event || !event.persisted) return;
      fetchToken().catch(function () { /* 401 sudah diarahkan fetchToken; gagal jaringan ditangani polling dashboard */ });
    });
  }

  /* Durasi animasi keluar (fix8): morf .9 dtk, fade terakhir selesai
     .95 dtk — navigasi di 1000 ms memberi 50 ms jeda supaya frame akhir
     sempat tercat sebelum pindah. Total 1,0 dtk, di tengah pita
     0,9–1,1 dtk yang disetujui. */
  const LOGOUT_ANIM_MS = 1000;
  /* Batas tunggu pencabutan sesi (fix8): POST /logout di LAN/Tailscale
     normalnya < 200 ms; 3 dtk cukup longgar untuk tailnet lambat, tapi
     cukup singkat supaya tombol Keluar tidak pernah menjebak pengguna
     bila server menggantung — sesudah itu tetap navigasi (logout
     idempotent; sesi server kedaluwarsa sendiri). */
  const LOGOUT_POST_TIMEOUT_MS = 3000;

  /* Penjaga fetch selama leaving (fix8): setelah POST /logout mencabut
     sesi, polling 2 detik yang sempat jalan akan dijawab 401 — dan
     apiFetch/getJSON/postJSON ketiga halaman langsung mengarahkan ke
     /login saat melihat 401, yang akan MEMOTONG animasi keluar di
     tengah jalan (peluang ~ separuh klik, jendela 950 ms vs interval
     2 dtk). Selama leaving, 401 diubah menjadi galat biasa (tanpa
     .status): pemanggil jatuh ke jalur "server tidak terjangkau"/data
     basi yang sudah ada — tak terlihat karena konten sedang memudar —
     dan TIDAK ada yang mengarahkan. Hanya 401 yang disentuh; respons
     lain dan galat jaringan diteruskan apa adanya. Penjaga dipasang
     SETELAH POST /logout selesai (POST sendiri tidak boleh disaring)
     dan dilepas tepat sebelum navigasi. Satu tempat di sini — bukan
     satu penjaga di tiap halaman — supaya ketiga halaman memakai
     mekanisme yang sama. */
  let originalFetch = null;
  function installLeavingFetchGuard() {
    if (originalFetch || typeof window.fetch !== "function") return;
    originalFetch = window.fetch;
    window.fetch = function () {
      var u = arguments[0] && (arguments[0].url || arguments[0]);
      if (typeof u === "string" && u.indexOf("/logout") !== -1) return originalFetch.apply(window, arguments);
      return originalFetch.apply(window, arguments).then(function (r) {
        if (r && r.status === 401) throw new Error("sesi dicabut (logout)");
        return r;
      });
    };
  }
  function removeLeavingFetchGuard() {
    if (originalFetch) { window.fetch = originalFetch; originalFetch = null; }
  }

  function navigateToLogin() {
    removeLeavingFetchGuard();
    try { sessionStorage.setItem("wp-from-logout", "1"); } catch (e) { /* tanpa flag: login biasa */ }
    clear();
    try { location.href = "/login"; } catch (e) { /* lingkungan tanpa location */ }
  }

  /* Logout (fix8): (a) POST /logout dan TUNGGU selesai — sesi benar-benar
     dicabut SEBELUM navigasi; (b) jalankan animasi keluar (kelas
     body.leaving, styles.css); (c) navigasi ke /login hanya setelah
     animasi selesai. (d) Bila POST menggantung: timeout 3 dtk, lalu
     tetap navigasi tanpa menjebak pengguna. (e) Perilaku lama
     dipertahankan: navigasi tetap terjadi apa pun hasil POST (gagal /
     jaringan mati tetap ke /login), tapi jangan navigasi sebelum POST
     selesai bila server terjangkau. Hormati prefers-reduced-motion:
     tanpa animasi, navigasi langsung setelah POST selesai (atau
     setelah timeout). */
  async function logout() {
    if (leaving) return;
    leaving = true;
    installLeavingFetchGuard();
    try { document.querySelectorAll(".err-banner").forEach(function(b){b.hidden=true;}); } catch(e){}
    try { document.body.classList.add("leaving"); } catch(e){}
    const revoke = (async function () {
      let t = null;
      try { t = await ensureToken(); } catch (e) { /* tanpa token: tetap coba logout */ }
      const headers = {};
      if (t) headers["X-CSRF-Token"] = t;
      try {
        await fetch("/logout", { method: "POST", headers: headers, cache: "no-store" });
      } catch (e) { /* jaringan gagal: tetap lanjut ke login */ }
    })();
    /* Balapan pencabutan vs timeout: balapan tidak membatalkan fetch —
       request yang menggantung dibiarkan berjalan di latar; navigasi
       sesudahnya menghentikannya. Yang dibatasi hanya waktu TUNGGU.
       Bila timeout yang menang, animasi DILEWATI dan navigasi langsung
       — pengguna sudah menunggu 3 dtk, jangan tambah 1 dtk lagi. */
    let timedOut = false;
    await Promise.race([
      revoke.catch(function () { /* sudah ditangani di dalam */ }),
      new Promise(function (resolve) { setTimeout(function () { timedOut = true; resolve(); }, LOGOUT_POST_TIMEOUT_MS); }),
    ]);
    const reduceMotion = typeof window.matchMedia === "function" &&
      window.matchMedia("(prefers-reduced-motion: reduce)").matches;
    if (reduceMotion || timedOut) {
      navigateToLogin();
      return;
    }
    installLeavingFetchGuard();
    /* Cabut penanda entry login (fix8, merge): data-enter="login" di
       <html> TIDAK PERNAH dihapus sesudah masuk — dan aturan
       login-naik-nya (html[data-enter="login"] .main > ..., spesifisitas
       0,3,1, fill both) MENANG atas aturan keluar
       body.leaving .main > * (0,2,1), sehingga fade keluar tidak jalan
       pada kartu-kartu itu di sesi yang diawali dari login. Menghapus
       atributnya di sini mematikan login-naik di sumbernya; animasi
       keluar lalu berlaku penuh. Di luar leaving, atribut tidak
       disentuh. */
    try { document.documentElement.removeAttribute("data-enter"); } catch (e) { /* tanpa document: animasi tetap jalan */ }
    try { document.body.classList.add("leaving"); } catch (e) { /* tanpa body: langsung navigasi */ }
    setTimeout(navigateToLogin, LOGOUT_ANIM_MS);
  }

  return { ensureToken: ensureToken, clear: clear, logout: logout, forbiddenMessage: forbiddenMessage, isLeaving: function(){return leaving;} };
})();
