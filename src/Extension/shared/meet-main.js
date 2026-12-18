(() => {
  "use strict";
  if (window.__monitoringMeetObserverInstalled || !window.RTCPeerConnection || !window.MonitoringMeet) return;
  window.__monitoringMeetObserverInstalled = true;
  const Original = window.RTCPeerConnection;
  const tracker = new window.MonitoringMeet.MeetTracker();
  const connections = new Set();
  let sampling = false;

  function post(state, code) {
    window.postMessage({
      source: "monitoring-kantor-meet",
      audioSending: state.audioSending,
      videoSending: state.videoSending,
      measuredAt: new Date().toISOString(),
      code: code || null
    }, location.origin);
  }

  async function sample() {
    if (sampling) return;
    sampling = true;
    let audioSending = false;
    let videoSending = false;
    let hadError = false;
    try {
      for (const connection of [...connections]) {
        try {
          const stats = await connection.getStats();
          const state = tracker.sample(connection, stats);
          audioSending ||= state.audioSending;
          videoSending ||= state.videoSending;
        } catch {
          hadError = true;
          connections.delete(connection);
          tracker.remove(connection);
        }
      }
      post({ audioSending, videoSending }, hadError ? "stats_failed" : null);
    } finally { sampling = false; }
  }

  window.RTCPeerConnection = new Proxy(Original, {
    construct(target, args, newTarget) {
      const connection = Reflect.construct(target, args, newTarget);
      connections.add(connection);
      connection.addEventListener("close", () => {
        connections.delete(connection);
        tracker.remove(connection);
      });
      sample().catch(() => post({ audioSending: false, videoSending: false }, "stats_failed"));
      return connection;
    }
  });
  setInterval(() => sample().catch(() => post({ audioSending: false, videoSending: false }, "stats_failed")), 5000);
  sample().catch(() => post({ audioSending: false, videoSending: false }, "stats_failed"));
})();
