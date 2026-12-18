(function (root, factory) {
  const api = factory();
  if (typeof module === "object" && module.exports) module.exports = api;
  root.MonitoringMeet = api;
})(globalThis, function () {
  "use strict";

  class MeetTracker {
    constructor() { this.connections = new Map(); this.states = new Map(); }

    sample(connectionId, report) {
      if (!connectionId) throw new Error("connectionId wajib diisi.");
      const current = new Map();
      const previous = this.connections.get(connectionId) || new Map();
      const values = report && typeof report.values === "function" ? report.values() : (report || []);
      for (const stat of values) {
        if (!stat || stat.type !== "outbound-rtp") continue;
        const kind = stat.kind || stat.mediaType;
        if ((kind !== "audio" && kind !== "video") || typeof stat.id !== "string") continue;
        const bytes = Number(stat.bytesSent) || 0;
        const packets = Number(stat.packetsSent) || 0;
        current.set(stat.id, { kind, bytes, packets });
      }
      this.connections.set(connectionId, current);
      const state = this._stateFor(current, previous);
      this.states.set(connectionId, state);
      return state;
    }

    _stateFor(current, previous) {
      const state = { audioSending: false, videoSending: false };
      for (const [id, sample] of current) {
        const before = previous.get(id);
        if (!before) continue;
        if ((sample.bytes > before.bytes || sample.packets > before.packets) &&
            sample.bytes >= before.bytes && sample.packets >= before.packets) {
          if (sample.kind === "audio") state.audioSending = true;
          if (sample.kind === "video") state.videoSending = true;
        }
      }
      return state;
    }

    getState() {
      const state = { audioSending: false, videoSending: false };
      for (const current of this.states.values()) {
        if (current.audioSending) state.audioSending = true;
        if (current.videoSending) state.videoSending = true;
      }
      return state;
    }

    remove(connectionId) { this.connections.delete(connectionId); this.states.delete(connectionId); }
    clear() { this.connections.clear(); this.states.clear(); }
  }

  return { MeetTracker };
});
