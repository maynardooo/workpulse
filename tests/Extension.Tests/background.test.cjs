const test = require("node:test");
const assert = require("node:assert/strict");
const { createBackground } = require("../../src/Extension/shared/background.js");

function event() {
  const listeners = [];
  return {
    listeners,
    addListener(fn) { listeners.push(fn); },
    async fire(...args) { for (const fn of listeners) await fn(...args); }
  };
}
const tick = () => new Promise(resolve => setImmediate(resolve));

function fakeApi() {
  const port = { messages: [], onMessage: event(), onDisconnect: event(), postMessage(message) { this.messages.push(structuredClone(message)); } };
  const api = {
    currentTabs: [],
    port,
    tabs: { onActivated: event(), onUpdated: event(), onRemoved: event(), query: async () => api.currentTabs },
    windows: { onFocusChanged: event() },
    runtime: {
      onMessage: event(), onStartup: event(), onInstalled: event(),
      connectNative() { return port; }
    },
    storage: { session: { get: async () => ({}), set: async () => {} } }
  };
  return api;
}

test("Event browser menggerakkan snapshot aktif dan Meet", async () => {
  const api = fakeApi();
  const first = { id: 1, windowId: 10, active: true, url: "https://contoh.invalid/one?x=1#f", title: "One" };
  api.currentTabs = [first];
  const store = createBackground(api, { browser: "chrome", sessionId: "session-events", logger: (code, error) => { throw new Error(`${code}: ${error}`); } });
  await tick(); await tick();
  assert.equal(api.port.messages.at(-1).active_tab.url, first.url);

  const second = { id: 2, windowId: 10, active: true, url: "https://meet.google.com/abc-defg-hij", title: "Meet" };
  api.currentTabs = [second];
  await api.tabs.onActivated.fire();
  await tick(); await tick();
  assert.equal(api.port.messages.at(-1).active_tab.tab_id, 2);

  await api.tabs.onUpdated.fire(2, { status: "complete" }, second);
  await api.windows.onFocusChanged.fire();
  await api.runtime.onMessage.fire({
    type: "meet-stats", audioSending: true, videoSending: false, measuredAt: new Date().toISOString()
  }, { tab: second });
  await tick(); await tick();
  assert.equal(api.port.messages.at(-1).meet_tabs[0].audio_sending, true);

  api.currentTabs = [];
  await api.tabs.onRemoved.fire(2);
  await tick(); await tick(); await tick();
  assert.equal(api.port.messages.at(-1).active_tab, null);
  assert.deepEqual(api.port.messages.at(-1).meet_tabs, []);
  await api.runtime.onStartup.fire();
  await api.runtime.onInstalled.fire();
  assert.equal(store.activeTab, null);
});
