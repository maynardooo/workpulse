// STUB — Milestone 1 (Scaffolding).
// Setara dengan chrome/background.js, memakai namespace `browser` (promise-based).
// Logika penuh dikerjakan di Milestone 3 (Tugas 3 rencana).
//
// TODO: sama seperti versi Chrome — deteksi streaming Meet yang sebenarnya
//       butuh content script; `tab.audible` hanya sinyal kasar.

const HOST_NAME = "id.monitoring.kantor.agent";

function isMeetTab(url) {
  return typeof url === "string" && url.startsWith("https://meet.google.com/");
}

async function reportActiveTab() {
  try {
    const [tab] = await browser.tabs.query({ active: true, lastFocusedWindow: true });
    if (!tab || !tab.url) return;

    const message = {
      type: "tab",
      browser: "firefox",
      url: tab.url,
      title: tab.title || "",
      meetStreaming: isMeetTab(tab.url) && tab.audible === true,
      timestamp: new Date().toISOString()
    };

    await browser.runtime.sendNativeMessage(HOST_NAME, message);
  } catch (err) {
    console.warn("[monitoring-kantor] gagal kirim tab aktif:", err);
  }
}

browser.tabs.onActivated.addListener(reportActiveTab);
browser.tabs.onUpdated.addListener((_tabId, changeInfo, tab) => {
  if (tab.active && changeInfo.url) reportActiveTab();
});
