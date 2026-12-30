/* Harness bersama tes dashboard JS (wwwroot) — Fase 2.6/2.7.
   app.js / pc-agent.js adalah skrip browser (bukan modul): dimuat apa adanya
   ke konteks vm Node dengan stub document/window/fetch minimal, lalu perilaku
   aslinya diuji. category.js yang asli dimuat dulu supaya kategorisasi ikut
   teruji, bukan stub. */
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const WWWROOT = path.join(__dirname, "..", "..", "server", "src", "WorkPulse.Server", "wwwroot");

const flush = async (n = 20) => { for (let i = 0; i < n; i++) await new Promise((r) => setImmediate(r)); };
function deferred() {
  let resolve, reject;
  const promise = new Promise((res, rej) => { resolve = res; reject = rej; });
  return { promise, resolve, reject };
}
async function waitFor(ctx, expr, tries = 200) {
  for (let i = 0; i < tries; i++) {
    if (vm.runInContext(expr, ctx)) return true;
    await new Promise((r) => setImmediate(r));
  }
  return false;
}
function okJson(data) { return { ok: true, status: 200, json: async () => data }; }

/* Elemen DOM stub: properti apa pun bisa dibaca/ditulis; metode DOM umum
   jadi no-op; querySelectorAll mengembalikan [] (tidak ada hasil). */
const EL_METHODS = ["addEventListener", "removeEventListener", "setAttribute",
  "getAttribute", "appendChild", "remove", "focus", "select", "scrollIntoView",
  "click", "replaceChildren"];
function makeEl() {
  const store = { value: "", textContent: "", innerHTML: "", hidden: true, disabled: false };
  const classList = { add() {}, remove() {}, toggle() {}, contains: () => false };
  return new Proxy(store, {
    get(t, p) {
      if (p === "classList") return classList;
      if (p === "style") return {};
      if (p === "dataset") return {};
      if (p === "querySelector") return () => makeEl();
      if (p === "querySelectorAll") return () => [];
      if (EL_METHODS.includes(p)) return () => {};
      if (p in t) return t[p];
      return undefined;
    },
    set(t, p, v) { t[p] = v; return true; },
  });
}
function makeDocument() {
  return {
    getElementById: () => makeEl(),
    querySelector: () => makeEl(),
    querySelectorAll: () => [],
    createElement: () => makeEl(),
    createTextNode: (t) => ({ textContent: String(t) }),
    addEventListener: () => {},
    body: makeEl(),
  };
}
function makeCtx(fetchImpl) {
  const sandbox = {
    console,
    document: makeDocument(),
    location: { href: "" },
    fetch: fetchImpl,
    setInterval: () => 1,
    clearInterval: () => {},
    setTimeout,
    clearTimeout,
  };
  sandbox.window = sandbox;
  const ctx = vm.createContext(sandbox);
  loadScript(ctx, "category.js");
  return { sandbox, ctx };
}
function loadScript(ctx, file) {
  vm.runInContext(fs.readFileSync(path.join(WWWROOT, file), "utf8"), ctx, { filename: file });
}

/* ---------- Data kaleng ---------- */
const NOW_ISO = new Date().toISOString();
function cannedAppResponse(url) {
  if (url === "/health") return okJson({ status: "ok" });
  if (url === "/rules") return okJson({ appRules: [{ app: "WINWORD.EXE", category: "kerja" }] });
  if (url === "/clients") return okJson([{ client_id: "pc1", hostname: "PC-1", display_name: null, last_seen: NOW_ISO, status: "online", enrolled: true }]);
  if (url === "/clients/discovered") return okJson([]);
  if (url.startsWith("/clients/pc1/timeline")) return okJson([{ state: 2, app: "WINWORD.EXE", title: "Dokumen", start: "2026-12-27T01:00:00+07:00", end: "2026-12-27T01:10:00+07:00", dur: 600 }]);
  if (url.startsWith("/clients/pc1/live")) return okJson({ state: 2, app: "WINWORD.EXE", title: "Dokumen", updated_at: NOW_ISO, since: NOW_ISO });
  throw new Error("URL tak dikenal di stub fetch: " + url);
}
const AGENT_ROW = {
  client_id: "pc1", hostname: "PC-1", display_name: null, lan_ip: "10.0.0.10",
  status: "online", status_reason: "", last_seen: NOW_ISO, agent_version: "1.2.3",
  service_status: "Berjalan", last_data_at: NOW_ISO, data_gap: "lengkap", enrolled: true,
};

module.exports = { vm, flush, deferred, waitFor, okJson, makeCtx, loadScript, cannedAppResponse, AGENT_ROW };
