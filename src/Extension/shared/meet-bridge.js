(() => {
  "use strict";
  window.addEventListener("message", event => {
    if (event.source !== window || event.origin !== location.origin || event.data?.source !== "monitoring-kantor-meet") return;
    if (event.data.code) console.warn(`[monitoring-kantor] ${event.data.code}`);
    const api = typeof browser !== "undefined" ? browser : chrome;
    Promise.resolve(api.runtime.sendMessage({
      type: "meet-stats",
      audioSending: event.data.audioSending === true,
      videoSending: event.data.videoSending === true,
      measuredAt: event.data.measuredAt
    })).catch(error => console.warn("[monitoring-kantor] meet_bridge_failed", error));
  });
})();
