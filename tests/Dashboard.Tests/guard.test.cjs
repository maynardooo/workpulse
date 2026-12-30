/* Tes guard polling dashboard JS — Fase 2.6 (S-6, WP-DASH-016).
   Jalankan: node --test tests/Dashboard.Tests/   (dari root repo) */
const test = require("node:test");
const assert = require("node:assert/strict");
const { vm, flush, deferred, waitFor, okJson, makeCtx, loadScript, cannedAppResponse, AGENT_ROW } = require("./harness.cjs");

test("2.6 app.js: load() kedua saat load pertama belum selesai tidak mengirim fetch baru (WP-DASH-016)", async () => {
  const calls = [];
  const gate = deferred();
  let holdHealth = true;
  const fetchStub = async (url) => {
    calls.push(String(url));
    if (String(url) === "/health" && holdHealth) await gate.promise;
    return cannedAppResponse(String(url));
  };
  const { ctx } = makeCtx(fetchStub);
  loadScript(ctx, "app.js"); // load() awal otomatis jalan, tertahan di /health
  await flush();
  assert.equal(calls.filter((u) => u === "/health").length, 1, "load awal memanggil /health sekali");
  vm.runInContext("load()", ctx); // load kedua saat masih in-flight
  await flush();
  assert.equal(calls.filter((u) => u === "/health").length, 1, "load kedua saat in-flight harus dilewati");
  holdHealth = false;
  gate.resolve();
  assert.equal(await waitFor(ctx, "state.loading === false"), true, "load pertama harus selesai");
  vm.runInContext("load()", ctx); // load sesudah selesai: boleh jalan lagi
  assert.equal(await waitFor(ctx, "state.loading === false"), true, "load ketiga harus selesai");
  assert.equal(calls.filter((u) => u === "/health").length, 2, "load sesudah selesai boleh jalan lagi");
});

test("2.6 pc-agent.js: refresh() kedua saat refresh pertama belum selesai tidak mengirim fetch baru (WP-DASH-016)", async () => {
  const calls = [];
  const gate = deferred();
  let hold = true;
  const fetchStub = async (url) => {
    calls.push(String(url));
    if (hold) await gate.promise;
    return okJson([AGENT_ROW]);
  };
  const { ctx } = makeCtx(fetchStub);
  loadScript(ctx, "pc-agent.js"); // refresh() awal otomatis jalan, tertahan
  await flush();
  assert.equal(calls.length, 1, "refresh awal memanggil /clients/agents sekali");
  vm.runInContext("refresh()", ctx); // refresh kedua saat masih in-flight
  await flush();
  assert.equal(calls.length, 1, "refresh kedua saat in-flight harus dilewati");
  hold = false;
  gate.resolve();
  assert.equal(await waitFor(ctx, "pollInFlight === false"), true, "refresh pertama harus selesai");
  vm.runInContext("refresh()", ctx); // refresh sesudah selesai: boleh jalan lagi
  assert.equal(await waitFor(ctx, "pollInFlight === false"), true, "refresh ketiga harus selesai");
  assert.equal(calls.length, 2, "refresh sesudah selesai boleh jalan lagi");
});
