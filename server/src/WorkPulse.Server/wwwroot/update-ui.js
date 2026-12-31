"use strict";
/* Update Agent (PC & Agent) + Check for updates server (Pengaturan).
   Alur Agent: Unggah -> Verifikasi -> Update Now. Tombol Verifikasi
   hanya menyala sesudah unggah berhasil; Update Now hanya sesudah
   verifikasi berhasil. Bila SHA-256 tidak cocok, pesan yang tampil
   persis dari server: "SHA 256 Gagal, keamanan file diragukan" dan
   Update Now tetap mati. Check server hanya jalan saat tombol
   diklik (server menghubungi GHCR hanya pada klik itu). */
(function () {
  const $ = (id) => document.getElementById(id);
  const SHA_GAGAL = "SHA 256 Gagal, keamanan file diragukan";

  async function csrfHeaders(extra) {
    const t = await window.WorkPulseCsrf.ensureToken();
    return Object.assign({ "X-CSRF-Token": t }, extra || {});
  }
  async function postJSON(path, body) {
    const r = await fetch(path, {
      method: "POST", cache: "no-store",
      headers: await csrfHeaders({ "Content-Type": "application/json" }),
      body: JSON.stringify(body || {}),
    });
    const data = await r.json().catch(() => ({}));
    if (!r.ok) {
      const err = new Error(data.error || data.message || ("Gagal (" + r.status + ")"));
      err.code = data.code || "";
      err.status = r.status;
      throw err;
    }
    return data;
  }
  function fmtBytes(n) {
    if (!Number.isFinite(n)) return "";
    if (n < 1024) return n + " B";
    if (n < 1024 * 1024) return (n / 1024).toFixed(1).replace(".", ",") + " KB";
    return (n / (1024 * 1024)).toFixed(1).replace(".", ",") + " MB";
  }

  /* ---------- Update Agent: Unggah -> Verifikasi -> Update Now ---------- */
  const fileInp = $("updFile");
  if (fileInp) {
    const verInp = $("updVersion"), shaInp = $("updSha"), minInp = $("updMinService");
    const btnUp = $("btnUploadAgent"), btnVerify = $("btnVerifyAgent"),
      btnNow = $("btnUpdateNow"), btnReload = $("btnReloadManifest");
    const msg = $("updateMsg"), offered = $("updateOffered"),
      fileInfo = $("updFileInfo"), bar = $("updProgressBar"),
      barWrap = $("updProgress"), barLabel = $("updProgressLabel");
    let stagedVersion = null;   // versi yang sudah terunggah (staged)
    let verified = false;

    function setMsg(text, kind) {
      msg.textContent = text || "";
      msg.className = "settings-msg upd-msg" + (kind ? " " + kind : "");
      if (kind === "err") msg.setAttribute("role", "alert");
      else msg.setAttribute("role", "status");
    }
    function refreshButtons() {
      const ready = fileInp.files.length > 0
        && /^\d+\.\d+\.\d+$/.test(verInp.value.trim())
        && /^[0-9a-fA-F]{64}$/.test(shaInp.value.trim());
      btnUp.disabled = !ready;
      btnVerify.disabled = !stagedVersion || verified;
      btnNow.disabled = !(stagedVersion && verified);
    }
    function resetStaged(note) {
      stagedVersion = null; verified = false;
      barWrap.hidden = true; bar.style.width = "0%";
      if (note) setMsg(note, "");
      refreshButtons();
    }
    function showFile() {
      const f = fileInp.files[0];
      fileInfo.textContent = f
        ? (f.name + " · " + fmtBytes(f.size) + (f.size > 100 * 1024 * 1024 ? " · melebihi batas 100 MB" : ""))
        : "Belum ada file dipilih. Format .zip, maksimal 100 MB.";
    }
    [verInp, shaInp, minInp].forEach((el) => el.addEventListener("input", () => {
      /* Isian berubah sesudah unggah: paket staged tidak lagi cocok
         dengan isian di layar — wajib unggah ulang. */
      if (stagedVersion) resetStaged("Isian berubah. Unggah ulang paket untuk melanjutkan.");
      refreshButtons();
    }));
    fileInp.addEventListener("change", () => {
      showFile();
      if (stagedVersion) resetStaged("File berubah. Unggah ulang paket untuk melanjutkan.");
      refreshButtons();
    });

    btnUp.addEventListener("click", async () => {
      const f = fileInp.files[0];
      if (!f) return;
      if (f.size > 100 * 1024 * 1024) { setMsg("File melebihi batas 100 MB.", "err"); return; }
      const form = new FormData();
      form.append("file", f);
      form.append("version", verInp.value.trim());
      form.append("sha256", shaInp.value.trim());
      if (minInp.value.trim()) form.append("min_service_version", minInp.value.trim());
      btnUp.disabled = true; btnVerify.disabled = true; btnNow.disabled = true;
      barWrap.hidden = false; bar.style.width = "0%";
      barLabel.textContent = "Mengunggah… 0%";
      setMsg("Mengunggah paket " + verInp.value.trim() + "…", "");
      try {
        const headers = await csrfHeaders();
        const data = await new Promise((resolve, reject) => {
          const xhr = new XMLHttpRequest();
          xhr.open("POST", "/admin/updates/upload");
          xhr.setRequestHeader("X-CSRF-Token", headers["X-CSRF-Token"]);
          xhr.upload.addEventListener("progress", (e) => {
            if (!e.lengthComputable) return;
            const pct = Math.round((e.loaded / e.total) * 100);
            bar.style.width = pct + "%";
            barLabel.textContent = "Mengunggah… " + pct + "%";
          });
          xhr.addEventListener("load", () => {
            let d = {};
            try { d = JSON.parse(xhr.responseText || "{}"); } catch (e) { /* bukan JSON */ }
            if (xhr.status >= 200 && xhr.status < 300) resolve(d);
            else {
              const err = new Error(d.error || d.message || ("Gagal (" + xhr.status + ")"));
              err.code = d.code || ""; err.status = xhr.status;
              reject(err);
            }
          });
          xhr.addEventListener("error", () => reject(new Error("Server tidak terjangkau.")));
          xhr.send(form);
        });
        stagedVersion = data.version || verInp.value.trim();
        verified = false;
        bar.style.width = "100%";
        barLabel.textContent = "Selesai diunggah · 100%";
        setMsg(data.sha256_match
          ? "Paket " + stagedVersion + " terunggah. Tekan Verifikasi untuk memeriksa SHA-256."
          : "Paket " + stagedVersion + " terunggah. Tekan Verifikasi untuk memeriksa SHA-256.", "ok");
      } catch (e) {
        stagedVersion = null; verified = false;
        barWrap.hidden = true;
        setMsg("Unggah gagal: " + e.message, "err");
      }
      refreshButtons();
    });

    btnVerify.addEventListener("click", async () => {
      if (!stagedVersion) return;
      btnVerify.disabled = true; btnNow.disabled = true;
      setMsg("Memverifikasi SHA-256 paket " + stagedVersion + "…", "");
      try {
        const data = await postJSON("/admin/updates/verify", { version: stagedVersion });
        verified = data.verified === true;
        if (verified) {
          setMsg("Verifikasi berhasil. Paket " + stagedVersion + " aman — tekan Update Now untuk menerbitkannya.", "ok");
        } else {
          setMsg(SHA_GAGAL, "err");
        }
      } catch (e) {
        verified = false;
        /* Pesan gagal SHA tampil PERSIS, tanpa tambahan apa pun. */
        if (e.code === "WP-UPD-008" || e.message === SHA_GAGAL) setMsg(SHA_GAGAL, "err");
        else setMsg("Verifikasi gagal: " + e.message, "err");
      }
      refreshButtons();
    });

    btnNow.addEventListener("click", async () => {
      if (!stagedVersion || !verified) return;
      btnNow.disabled = true; btnVerify.disabled = true;
      setMsg("Menerbitkan update Agent " + stagedVersion + "…", "");
      try {
        const data = await postJSON("/admin/updates/publish", { version: stagedVersion });
        offered.textContent = "Versi ditawarkan: " + (data.version || stagedVersion);
        setMsg("Update Agent " + (data.version || stagedVersion) + " diterbitkan. PC akan mengunduh dan memasangnya otomatis.", "ok");
        stagedVersion = null; verified = false;
        barWrap.hidden = true;
      } catch (e) {
        setMsg("Update Now gagal: " + e.message, "err");
      }
      refreshButtons();
    });

    if (btnReload) {
      btnReload.addEventListener("click", async () => {
        setMsg("Memuat ulang…", "");
        try {
          const d = await postJSON("/admin/updates/reload", {});
          const v = d.offered_version || d.version || d.latest_version || d.manifest_version || "";
          offered.textContent = v ? ("Versi ditawarkan: " + v) : "Belum ada update Agent yang diterbitkan.";
          setMsg("Berhasil dimuat ulang.", "ok");
        } catch (e) { setMsg("Gagal: " + e.message, "err"); }
      });
    }
    showFile();
    refreshButtons();
  }

  /* ---------- Check for updates server (Pengaturan) ---------- */
  const btnCheck = $("btnCheckServer");
  if (btnCheck) {
    const cur = $("serverCurrentVersion"), latest = $("serverLatestVersion"),
      msg = $("serverUpdateMsg");
    btnCheck.addEventListener("click", async () => {
      btnCheck.disabled = true;
      msg.className = "settings-msg upd-msg";
      msg.textContent = "Memeriksa versi terbaru…";
      try {
        const r = await fetch("/admin/updates/check-server", {
          cache: "no-store", headers: { Accept: "application/json" },
        });
        const d = await r.json().catch(() => ({}));
        if (!r.ok) throw new Error(d.error || ("Gagal (" + r.status + ")"));
        cur.textContent = d.current_version || "tidak diketahui";
        if (d.ok === false) {
          latest.textContent = "—";
          msg.className = "settings-msg upd-msg err";
          msg.textContent = d.error || "Pemeriksaan gagal. Coba lagi nanti.";
        } else {
          latest.textContent = d.latest_version || "—";
          const kapan = d.checked_at_utc
            ? " Diperiksa " + new Intl.DateTimeFormat("id-ID", {
                day: "numeric", month: "long", year: "numeric",
                hour: "2-digit", minute: "2-digit", hour12: false,
              }).format(new Date(d.checked_at_utc)).replace(/\./g, ":") + "."
            : "";
          if (d.update_available) {
            msg.className = "settings-msg upd-msg ok";
            msg.textContent = "Ada versi baru " + d.latest_version
              + ". Pasang dari terminal server: docker compose pull lalu docker compose up -d." + kapan;
          } else {
            msg.className = "settings-msg upd-msg ok";
            msg.textContent = "Server sudah memakai versi terbaru (" + (d.current_version || d.latest_version) + ")." + kapan;
          }
        }
      } catch (e) {
        msg.className = "settings-msg upd-msg err";
        msg.textContent = "Pemeriksaan gagal: " + e.message;
      }
      btnCheck.disabled = false;
    });
  }
})();
