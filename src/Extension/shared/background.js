(function (root, factory) {
  const snapshots = root.MonitoringSnapshots || (typeof require === "function" ? require("./snapshot-store.js") : null);
  const api = factory(snapshots);
  if (typeof module === "object" && module.exports) module.exports = api;
  root.MonitoringBackground = api;
})(globalThis, function (snapshots) {
  "use strict";

  function createBackground(api, config) {
    const logger = config.logger || (() => {});
    const store = new snapshots.SnapshotStore({
      browser: config.browser,
      runtime: api.runtime,
      storage: api.storage,
      now: config.now,
      sessionId: config.sessionId,
      logger
    });
    const ready = store.initialize();
    const afterReady = action => ready.then(action).catch(error => logger("background_event_failed", error));

    function refreshActiveTab() {
      return afterReady(async () => {
        const tabs = await api.tabs.query({ active: true, lastFocusedWindow: true });
        store.setActiveTab(tabs[0] || null);
      });
    }

    api.tabs.onActivated.addListener(refreshActiveTab);
    api.tabs.onUpdated.addListener((_tabId, changeInfo, tab) => {
      if (tab.active && (changeInfo.url !== undefined || changeInfo.title !== undefined || changeInfo.status === "complete")) {
        refreshActiveTab();
      }
    });
    api.tabs.onRemoved.addListener(tabId => {
      afterReady(() => {
        const wasActive = store.removeTab(tabId);
        if (wasActive) return refreshActiveTab();
        return undefined;
      });
    });
    api.windows.onFocusChanged.addListener(refreshActiveTab);
    api.runtime.onMessage.addListener((message, sender) => {
      if (message?.type !== "meet-stats" || !sender.tab) return;
      afterReady(() => store.reportMeet({
        tabId: sender.tab.id,
        url: sender.tab.url,
        audioSending: message.audioSending,
        videoSending: message.videoSending,
        measuredAt: message.measuredAt
      }));
    });
    if (api.runtime.onStartup) api.runtime.onStartup.addListener(refreshActiveTab);
    if (api.runtime.onInstalled) api.runtime.onInstalled.addListener(refreshActiveTab);
    refreshActiveTab();
    return store;
  }

  return { createBackground };
});

if (typeof MONITORING_BROWSER_CONFIG !== "undefined" && typeof chrome !== "undefined" && !globalThis.__monitoringBackgroundStarted) {
  globalThis.__monitoringBackgroundStarted = true;
  const extensionApi = typeof browser !== "undefined" ? browser : chrome;
  MonitoringBackground.createBackground(extensionApi, {
    browser: MONITORING_BROWSER_CONFIG.browser,
    logger: (code, detail) => console.warn(`[monitoring-kantor] ${code}`, detail || "")
  });
}
