/* WorkPulse — animasi panel berurutan + scroll halaman .
   Panel tersembunyi hanya bila JS aktif (class .js di <html>); --i menurut
   urutan DOM (maks 6); IntersectionObserver (threshold 0.12) menambahkan
   .panel-in SEKALI saat panel masuk layar, lalu berhenti mengamati. Panel di
   atas layar beranimasi saat muat; panel bawah layar saat di-scroll ke sana.
   Polling data 2 detik TIDAK memanggil ini lagi — isi panel diperbarui tanpa
   menyentuh class .panel-in, jadi animasi tidak berulang. Bila IO tak ada,
   semua panel langsung .panel-in. .card/.kpi dicakup sebagai padanan live
   dari .panel contoh; login.html tidak memuat berkas ini. */
(function () {
  "use strict";
  document.documentElement.classList.add("js");
  function playPanels(root) {
    var panels = root.querySelectorAll(".panel, .card, .kpi");
    panels.forEach(function (el, i) {
      el.style.setProperty("--i", Math.min(i, 6));
    });
    if (!("IntersectionObserver" in window)) {
      panels.forEach(function (el) { el.classList.add("panel-in"); });
      return;
    }
    var io = new IntersectionObserver(function (entries) {
      entries.forEach(function (e) {
        if (e.isIntersecting) {
          e.target.classList.add("panel-in");
          io.unobserve(e.target);
        }
      });
    }, { threshold: 0.12 });
    panels.forEach(function (el) { io.observe(el); });
  }
  function run() { playPanels(document); }
  if (document.readyState === "loading") {
    document.addEventListener("DOMContentLoaded", run);
  } else {
    run();
  }
  window.WorkPulsePanels = { playPanels: playPanels };
})();

/* Navbar bawah HP mengecil saat scroll turun, terbuka saat scroll naik /
   paling bawah / tap navbar . Transform saja di CSS
   (body.nav-mini), di sini hanya kelasnya. Hanya <=900px; desktop utuh. */
(function () {
  "use strict";
  function init() {
    var nav = document.querySelector(".bottomnav");
    if (!nav) return;
    var mq = window.matchMedia("(max-width: 900px)");
    var main = document.querySelector(".main");
    var lastY = 0, acc = 0, ticking = false;
    function y() {
      return Math.max(window.scrollY || 0,
        document.documentElement.scrollTop || 0,
        main ? main.scrollTop || 0 : 0);
    }
    function atBottom() {
      var doc = document.documentElement;
      var winBottom = (window.innerHeight + (window.scrollY || 0)) >= (doc.scrollHeight - 24);
      var mainBottom = main && main.scrollHeight > main.clientHeight + 24 &&
        (main.scrollTop + main.clientHeight) >= (main.scrollHeight - 24);
      return winBottom || mainBottom;
    }
    function expand() { document.body.classList.remove("nav-mini"); }
    function update() {
      ticking = false;
      if (!mq.matches) { expand(); lastY = y(); acc = 0; return; }
      var cur = y(), d = cur - lastY;
      lastY = cur;
      if (cur <= 40 || atBottom()) { expand(); acc = 0; return; }
      if ((d > 0 && acc < 0) || (d < 0 && acc > 0)) acc = 0;
      acc += d;
      if (acc > 28 && cur > 90) { document.body.classList.add("nav-mini"); acc = 0; }
      else if (acc < -14) { expand(); acc = 0; }
    }
    function onScroll() {
      if (!ticking) { ticking = true; window.requestAnimationFrame(update); }
    }
    window.addEventListener("scroll", onScroll, { passive: true });
    if (main) main.addEventListener("scroll", onScroll, { passive: true });
    window.addEventListener("resize", onScroll, { passive: true });
    nav.addEventListener("pointerdown", expand, { passive: true });
    nav.addEventListener("focusin", expand);
    lastY = y();
  }
  if (document.readyState === "loading") {
    document.addEventListener("DOMContentLoaded", init);
  } else { init(); }
})();
