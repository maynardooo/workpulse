const test = require("node:test");
const assert = require("node:assert/strict");
const { SnapshotStore, HOST_NAME, STORAGE_KEY } = require("../../src/Extension/shared/snapshot-store.js");

function event() { const listeners = []; return { listeners, addListener(fn) { listeners.push(fn); } }; }
function fakeRuntime() {
  const ports = [];
  return {
    ports,
    connectNative(name) {
      assert.equal(name, HOST_NAME);
      const port = {
        name,
        messages: [],
        onMessage: event(),
        onDisconnect: event(),
        postMessage(message) { this.messages.push(structuredClone(message)); }
      };
      ports.push(port);
      return port;
    }
  };
}
function fakeStorage(initial) {
  return { data: initial || {}, session: {
    get: async key => ({ [key]: initial?.[key] }),
    set: async value => Object.assign(initial, value)
  } };
}
const tick = () => new Promise(resolve => setImmediate(resolve));
function make(nowValue = Date.now()) {
  let now = nowValue;
  const runtime = fakeRuntime();
  const storage = fakeStorage({});
  const store = new SnapshotStore({ browser: "chrome", runtime, storage, sessionId: "session-test", now: () => now });
  return { store, runtime, storage, advance: value => { now = value; } };
}

test("Startup dan perubahan tab mengirim full snapshot berurutan", async () => {
  const { store, runtime } = make();
  await store.initialize();
  assert.equal(runtime.ports[0].messages[0].sequence, 1);
  store.setActiveTab({ id: 7, windowId: 8, url: "https://contoh.invalid/a?x=1#f", title: "A" });
  await tick();
  const sent = runtime.ports[0].messages.at(-1);
  assert.equal(sent.sequence, 2);
  assert.equal(sent.active_tab.url, "https://contoh.invalid/a?x=1#f");
  assert.equal(sent.browser, "chrome");
});

test("Meet masuk snapshot dan berhenti/close mengosongkannya", async () => {
  const { store, runtime } = make();
  await store.initialize();
  store.reportMeet({ tabId: 1, url: "https://meet.google.com/abc-defg-hij", audioSending: true, measuredAt: new Date().toISOString() });
  await tick();
  assert.equal(runtime.ports[0].messages.at(-1).meet_tabs.length, 1);
  store.reportMeet({ tabId: 1, url: "https://meet.google.com/abc-defg-hij", audioSending: false, measuredAt: new Date().toISOString() });
  store.removeTab(1);
  await tick();
  assert.deepEqual(runtime.ports[0].messages.at(-1).meet_tabs, []);
});

test("Pengukuran Meet basi tidak dikirim", async () => {
  const current = Date.now();
  const { store, runtime } = make(current);
  await store.initialize();
  store.reportMeet({ tabId: 1, url: "https://meet.google.com/abc", audioSending: true, measuredAt: new Date(current - 21000).toISOString() });
  await tick();
  assert.deepEqual(runtime.ports[0].messages.at(-1).meet_tabs, []);
});

test("Disconnect memulihkan koneksi dan snapshot terbaru", async () => {
  const { store, runtime } = make();
  await store.initialize();
  const first = runtime.ports[0];
  store.setActiveTab({ id: 1, windowId: 1, url: "https://contoh.invalid/latest", title: "Latest" });
  await tick();
  first.onDisconnect.listeners[0]();
  assert.equal(store.port, null);
  clearTimeout(store.reconnectTimer);
  store.reconnectTimer = null;
  store.connect();
  assert.equal(runtime.ports.length, 2);
  assert.equal(runtime.ports[1].messages[0].active_tab.url, "https://contoh.invalid/latest");
});

test("Snapshot terakhir disimpan ke storage.session dan dipulihkan", async () => {
  const { store, storage } = make();
  await store.initialize();
  store.setActiveTab({ id: 1, windowId: 1, url: "https://contoh.invalid/session", title: "Session" });
  await tick();
  await tick();
  assert.equal(storage.data[STORAGE_KEY].activeTab.url, "https://contoh.invalid/session");
  const runtime = fakeRuntime();
  const restored = new SnapshotStore({ browser: "chrome", runtime, storage, now: () => Date.now() });
  await restored.initialize();
  assert.equal(restored.sessionId, store.sessionId);
  assert.equal(restored.activeTab.url, "https://contoh.invalid/session");
});
