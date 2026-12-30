"use strict";
/* Perbaikan inspect 2026-12-28 — siap deploy, muat paling akhir tiap halaman */
(function(){
  // Logo WorkPulse klik kembali Dashboard, animasi panel tetap jalan
  document.querySelectorAll(".side .logo,.logo-mini").forEach(function(el){
    el.setAttribute("role","link");el.setAttribute("tabindex","0");
    el.setAttribute("aria-label","WorkPulse, kembali ke Dashboard");
    function go(){location.href="/";}
    el.addEventListener("click",go);
    el.addEventListener("keydown",function(e){if(e.key==="Enter"||e.key===" "){e.preventDefault();go();}});
  });
  // CSV aman formula spreadsheet: awali sel berbahaya dengan apostrof
  window.wpCsvCell=function(s){s=String(s==null?"":s);if(/^[=+\-@\t\r]/.test(s))s="'"+s;return /[",\n]/.test(s)?'"'+s.replace(/"/g,'""')+'"':s;};
  // Polling berhenti saat tab tersembunyi
  window.wpPollVisible=function(){return document.visibilityState==="visible";};
})();
