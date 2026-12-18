(function (root, factory) {
  const utils = root.MonitoringBrowserUtils || (typeof require === "function" ? require("./browser-utils.js") : null);
  const api = factory(utils);
  if (typeof module === "object" && module.exports) module.exports = api;
  root.MonitoringSnapshots = api;
})(globalThis, function (utils) {
  "use strict";
  const HOST_NAME = "id.monitoring.kantor.agent";
  const STORAGE_KEY = "monitoringKantorSnapshot";
  const MEET_TTL_MS = 20000;

  class SnapshotStore {
    constructor(options) {
      this.browser = options.browser;
      this.runtime = options.runtime;
      this.storage = options.storage;
      this.logger = options.logger || (() => {});
      this.now = options.now || (() => Date.now());
      this.sessionId = options.sessionId || crypto.randomUUID();
      this.sequence = 0;
      this.activeTab = null;
      this.meetTabs = new Map();
      this.port = null;
      this.sendScheduled = false;
      this.persistScheduled = false;
      this.reconnectDelay = 1000;
      this.reconnectTimer = null;
    }

    async initialize() {
      const stored = await this.storage.session.get(STORAGE_KEY);
      const value = stored?.[STORAGE_KEY];
      if (value && typeof value === "object") {
        if (typeof value.sessionId === "string") this.sessionId = value.sessionId;
        if (Number.isSafeInteger(value.sequence) && value.sequence >= 0) this.sequence = value.sequence;
        this.activeTab = value.activeTab || null;
        for (const meet of value.meetTabs || []) {
          if (utils.isMeetUrl(meet.url) && Number.isInteger(meet.tab_id)) this.meetTabs.set(meet.tab_id, meet);
        }
      }
      this.connect();
    }

    setActiveTab(tab) {
      this.activeTab = utils.normalizeActiveTab(tab);
      this.changed();
    }

    reportMeet(message) {
      if (!message || !Number.isInteger(message.tabId) || message.tabId <= 0 || !utils.isMeetUrl(message.url)) return;
      const sending = message.audioSending === true || message.videoSending === true;
      if (!sending) { this.removeMeet(message.tabId); return; }
      const measured = new Date(message.measuredAt);
      if (Number.isNaN(measured.getTime())) return;
      this.meetTabs.set(message.tabId, {
        tab_id: message.tabId,
        url: message.url,
        audio_sending: message.audioSending === true,
        video_sending: message.videoSending === true,
        measured_at: measured.toISOString()
      });
      this.changed();
    }

    removeMeet(tabId) {
      if (this.meetTabs.delete(tabId)) this.changed();
    }

    removeTab(tabId) {
      const wasActive = this.activeTab?.tab_id === tabId;
      if (wasActive) this.activeTab = null;
      const hadMeet = this.meetTabs.delete(tabId);
      if (wasActive || hadMeet) this.changed();
      return wasActive;
    }

    changed() {
      this.schedulePersist();
      if (this.sendScheduled) return;
      this.sendScheduled = true;
      queueMicrotask(() => {
        this.sendScheduled = false;
        this.sendSnapshot();
      });
    }

    createSnapshot() {
      const now = this.now();
      const meetTabs = [];
      for (const [tabId, meet] of this.meetTabs) {
        const age = now - new Date(meet.measured_at).getTime();
        if (age > MEET_TTL_MS || age < -5000) { this.meetTabs.delete(tabId); continue; }
        meetTabs.push(meet);
      }
      return {
        protocol_version: 1,
        type: "browser_snapshot",
        session_id: this.sessionId,
        sequence: this.sequence + 1,
        browser: this.browser,
        sent_at: new Date(now).toISOString(),
        active_tab: this.activeTab,
        meet_tabs: meetTabs
      };
    }

    sendSnapshot() {
      if (!this.port) return false;
      const snapshot = this.createSnapshot();
      try {
        this.port.postMessage(snapshot);
        this.sequence = snapshot.sequence;
        this.schedulePersist();
        return true;
      } catch (error) {
        this.logger("native_post_failed", error);
        this.handleDisconnect();
        return false;
      }
    }

    connect() {
      if (this.port || this.reconnectTimer) return;
      try {
        const port = this.runtime.connectNative(HOST_NAME);
        this.port = port;
        this.reconnectDelay = 1000;
        port.onMessage.addListener(message => {
          if (message?.type === "ping") this.sendSnapshot();
          if (message?.type === "ack" && message.accepted === false) this.logger("agent_rejected", message.error_code);
        });
        port.onDisconnect.addListener(() => {
          if (this.port === port) this.handleDisconnect();
        });
        this.sendSnapshot();
      } catch (error) {
        this.logger("native_connect_failed", error);
        this.handleDisconnect();
      }
    }

    handleDisconnect() {
      this.port = null;
      if (this.reconnectTimer) return;
      const delay = this.reconnectDelay;
      this.reconnectDelay = Math.min(this.reconnectDelay * 2, 10000);
      this.reconnectTimer = setTimeout(() => {
        this.reconnectTimer = null;
        this.connect();
      }, delay);
    }

    schedulePersist() {
      if (this.persistScheduled) return;
      this.persistScheduled = true;
      queueMicrotask(async () => {
        this.persistScheduled = false;
        try {
          await this.storage.session.set({ [STORAGE_KEY]: {
            sessionId: this.sessionId,
            sequence: this.sequence,
            activeTab: this.activeTab,
            meetTabs: [...this.meetTabs.values()]
          } });
        } catch (error) { this.logger("session_persist_failed", error); }
      });
    }
  }

  return { SnapshotStore, HOST_NAME, STORAGE_KEY, MEET_TTL_MS };
});
