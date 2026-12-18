(function (root, factory) {
  const api = factory();
  if (typeof module === "object" && module.exports) module.exports = api;
  root.MonitoringBrowserUtils = api;
})(globalThis, function () {
  "use strict";

  function isMeetUrl(value) {
    if (typeof value !== "string") return false;
    try {
      const url = new URL(value);
      return url.protocol === "https:" && url.hostname.toLowerCase() === "meet.google.com";
    } catch {
      return false;
    }
  }

  function normalizeActiveTab(tab) {
    if (!tab || !Number.isInteger(tab.id) || tab.id <= 0 ||
        !Number.isInteger(tab.windowId) || tab.windowId <= 0 ||
        typeof tab.url !== "string" || tab.url.trim() === "") return null;
    try { new URL(tab.url); } catch { return null; }
    return {
      tab_id: tab.id,
      window_id: tab.windowId,
      url: tab.url,
      title: typeof tab.title === "string" ? tab.title : ""
    };
  }

  return { isMeetUrl, normalizeActiveTab };
});
