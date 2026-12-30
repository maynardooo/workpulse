/* WorkPulse — hapus koneksi PC .
   Satu modul dipakai Dashboard (index.html) dan PC & Agent
   (pc-agent.html): tombol "Hapus koneksi" di tiap baris Daftar PC
   membuka satu <dialog> yang sama; hapus hanya jalan bila ketikan
   sama persis dengan nama PC (case sensitive), dan server memeriksa
   ulang nama itu sebelum menghapus apa pun.
   - Delegasi klik di tbody (baris di-render ulang tiap polling 2 dtk,
     listener langsung akan hilang).
   - Pesan galat tampil DI DALAM dialog (modal tetap terbuka supaya
     admin bisa perbaiki ketikan); pesan sukses tampil di .form-msg
     halaman setelah modal tertutup.
   - CSRF dari window.WorkPulseCsrf (csrf.js); 401 → /login, 403 →
     token dibuang + pesan login ulang. */
"use strict";

window.WorkPulseHapusPc = (function () {
  var dlg = null;
  var namaPc = null;
  var inp = null;
  var msg = null;
  var del = null;
  var batal = null;
  var pageMsg = null;
  var refreshFn = null;
  var current = null;

  function $(id) { return document.getElementById(id); }

  function setDlgMsg(text) {
    if (!msg) return;
    if (!text) { msg.textContent = ""; msg.hidden = true; return; }
    msg.textContent = text;
    msg.hidden = false;
  }

  function setPageMsg(text) {
    if (!pageMsg) return;
    if (!text) { pageMsg.textContent = ""; pageMsg.hidden = true; return; }
    pageMsg.textContent = text;
    pageMsg.hidden = false;
  }

  function syncDelDisabled() {
    if (!del || !current) return;
    del.disabled = inp.value !== current.pcName;
  }

  function openDialog(clientId, pcName) {
    if (!dlg) return;
    current = { clientId: clientId, pcName: pcName };
    namaPc.textContent = pcName;
    inp.value = "";
    inp.placeholder = pcName;
    setDlgMsg("");
    del.disabled = true;
    if (!dlg.open) dlg.showModal();
    inp.focus();
  }

  async function doDelete() {
    if (!current || !del || del.disabled) return;
    var name = inp.value;
    if (!name) return;
    del.disabled = true;
    try {
      var token = await window.WorkPulseCsrf.ensureToken();
      var r = await fetch("/admin/clients/delete", {
        method: "POST",
        headers: { "Content-Type": "application/json", "X-CSRF-Token": token },
        body: JSON.stringify({ clientId: current.clientId, name: name }),
        cache: "no-store"
      });
      if (r.status === 401) {
        try { location.href = "/login"; } catch (e) { /* lingkungan tanpa location */ }
        return;
      }
      if (r.status === 403) {
        window.WorkPulseCsrf.clear();
        setDlgMsg(window.WorkPulseCsrf.forbiddenMessage());
        syncDelDisabled();
        return;
      }
      var data = await r.json().catch(function () { return {}; });
      if (r.ok) {
        var pcName = current.pcName;
        dlg.close();
        current = null;
        setPageMsg("Koneksi PC " + pcName + " dihapus.");
        if (typeof refreshFn === "function") refreshFn();
        return;
      }
      setDlgMsg((data && data.error) || ("Gagal menghapus (" + r.status + ")."));
      syncDelDisabled();
    } catch (e) {
      setDlgMsg("Server tidak terjangkau — coba lagi.");
      syncDelDisabled();
    }
  }

  function init(opts) {
    dlg = $("dlgHapus");
    if (!dlg) return;
    namaPc = $("namaPc");
    inp = $("inpHapus");
    msg = $("dlgHapusMsg");
    del = $("delHapus");
    batal = $("batalHapus");
    if (!namaPc || !inp || !del || !batal) return;
    pageMsg = opts && opts.msgId ? $(opts.msgId) : null;
    refreshFn = opts && typeof opts.refresh === "function" ? opts.refresh : null;

    var body = opts && opts.tableBodyId ? $(opts.tableBodyId) : null;
    if (body) {
      body.addEventListener("click", function (event) {
        var btn = event.target && event.target.closest ? event.target.closest(".btn-del") : null;
        if (!btn) return;
        var clientId = btn.getAttribute("data-client-id");
        var pcName = btn.getAttribute("data-pc-name");
        if (!clientId || !pcName) return;
        openDialog(clientId, pcName);
      });
    }

    inp.addEventListener("input", syncDelDisabled);
    batal.addEventListener("click", function () { dlg.close(); });
    del.addEventListener("click", doDelete);
    dlg.addEventListener("click", function (event) {
      if (event.target === dlg) dlg.close();
    });
    dlg.addEventListener("close", function () { current = null; });
  }

  return { init: init };
})();
