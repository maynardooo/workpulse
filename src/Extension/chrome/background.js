// STUB — Milestone 1 (Scaffolding).
// Logika penuh dikerjakan di Milestone 3 (Tugas 3 rencana):
//   - kirim URL lengkap tab aktif ke MonitorAgent via native messaging,
//   - deteksi tab Google Meet yang sedang streaming audio/video (sinyal rapat).
//
// TODO: deteksi streaming yang sebenarnya butuh content script yang membaca
//       status media di halaman Meet. `tab.audible` di bawah ini hanya sinyal kasar.
// TODO: simpan antrean pesan di chrome.storage bila native host belum siap,
//       lalu kirim ulang (jangan sampai URL hilang).

const HOST_NAME = "id.monitoring.kantor.agent";

function isMeetTab(url) {
  return typeof url === "string" && url.startsWith("https://meet.google.com/");
}

async function reportActiveTab() {
  try {
    const [tab] = await chrome.tabs.query({ active: true, lastFocusedWindow: true });
    if (!tab || !tab.url) return;

    const message = {
      type: "tab",
      browser: "chrome",
      url: tab.url,
      title: tab.title || "",
      meetStreaming: isMeetTab(tab.url) && tab.audible === true,
      timestamp: new Date().toISOString()
    };

    await chrome.runtime.sendNativeMessage(HOST_NAME, message);
  } catch (err) {
    // TODO: log error (mis. ke chrome.storage) — jangan crash service worker.
    console.warn("[monitoring-kantor] gagal kirim tab aktif:", err);
  }
}

chrome.tabs.onActivated.addListener(reportActiveTab);
chrome.tabs.onUpdated.addListener((_tabId, changeInfo, tab) => {
  if (tab.active && changeInfo.url) reportActiveTab();
});
