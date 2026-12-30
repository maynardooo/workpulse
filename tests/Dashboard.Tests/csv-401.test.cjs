/* Tes perbaikan dashboard — Fase 2.7 (WP-DASH-003 CSV, WP-DASH-001 401).
   Jalankan: node --test tests/Dashboard.Tests/   (dari root repo) */
const test = require("node:test");
const assert = require("node:assert/strict");
const { vm, flush, waitFor, makeCtx, loadScript, cannedAppResponse } = require("./harness.cjs");

test("2.7 app.js: CSV kolom kategori berisi label kategori, bukan '[object Object]' (WP-DASH-003)", async () => {
  const { ctx } = makeCtx(async (url) => cannedAppResponse(String(url)));
  loadScript(ctx, "app.js");
  assert.equal(await waitFor(ctx, "state.loading === false"), true, "load awal harus selesai");
  const csv = vm.runInContext("buildCsv()", ctx);
  assert.ok(!csv.includes("[object Object]"), "CSV tidak boleh berisi [object Object]");
  const lines = csv.trim().split("\n");
  assert.equal(lines.length, 2, "header + 1 baris interval");
  const cols = lines[1].split(",");
  assert.equal(cols[cols.length - 1], "Kerja", "kolom kategori baris contoh = label kategori (WINWORD.EXE -> kerja)");
});

test("2.7 pc-agent.js: respons 401 mengarahkan ke /login tanpa banner (WP-DASH-001)", async () => {
  const calls = [];
  const fetchStub = async (url) => {
    calls.push(String(url));
    return { ok: false, status: 401, json: async () => ({}) };
  };
  const { sandbox, ctx } = makeCtx(fetchStub);
  loadScript(ctx, "pc-agent.js");
  await flush();
  assert.equal(sandbox.location.href, "/login", "401 harus redirect ke /login");
  assert.equal(vm.runInContext("errBanner.hidden", ctx), true, "401 langsung redirect, bukan banner");
  assert.equal(calls.length, 1, "tidak ada fetch ulang sesudah 401");
});

test("2.7 pc-agent.js: respons 500 tetap menampilkan banner, bukan redirect (kontrol WP-DASH-001)", async () => {
  const fetchStub = async () => ({ ok: false, status: 500, json: async () => ({}) });
  const { sandbox, ctx } = makeCtx(fetchStub);
  loadScript(ctx, "pc-agent.js");
  await flush();
  assert.equal(sandbox.location.href, "", "500 bukan 401: tidak redirect");
  assert.equal(vm.runInContext("errBanner.hidden", ctx), false, "banner error tampil untuk 500");
});
