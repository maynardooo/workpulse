const test = require("node:test");
const assert = require("node:assert/strict");
const { MeetTracker } = require("../../src/Extension/shared/meet-tracker.js");
const { isMeetUrl, normalizeActiveTab } = require("../../src/Extension/shared/browser-utils.js");

const outbound = (id, kind, bytesSent, packetsSent = 1) => ({ type: "outbound-rtp", id, kind, bytesSent, packetsSent });

test("URL Meet dibatasi HTTPS dan host persis", () => {
  assert.equal(isMeetUrl("https://meet.google.com/abc-defg-hij"), true);
  assert.equal(isMeetUrl("https://meet.google.com.evil.invalid/abc"), false);
  assert.equal(isMeetUrl("http://meet.google.com/abc"), false);
  assert.equal(isMeetUrl("https://contoh.invalid/"), false);
});

test("Tab aktif mempertahankan URL lengkap dan judul", () => {
  const tab = normalizeActiveTab({ id: 1, windowId: 2, url: "https://contoh.invalid/a?x=1#frag", title: "Judul" });
  assert.equal(tab.url, "https://contoh.invalid/a?x=1#frag");
  assert.equal(tab.title, "Judul");
  assert.equal(normalizeActiveTab({ id: 1, windowId: 2, url: "" }), null);
});

test("Sampel pertama menjadi baseline, counter naik menjadi streaming", () => {
  const tracker = new MeetTracker();
  assert.deepEqual(tracker.sample("pc1", [outbound("a", "audio", 100, 10)]), { audioSending: false, videoSending: false });
  assert.deepEqual(tracker.sample("pc1", [outbound("a", "audio", 200, 20)]), { audioSending: true, videoSending: false });
  assert.equal(tracker.getState().audioSending, true);
});

test("Counter tetap dan reset tidak menjadi streaming", () => {
  const tracker = new MeetTracker();
  tracker.sample("pc1", [outbound("a", "audio", 100, 10)]);
  tracker.sample("pc1", [outbound("a", "audio", 200, 20)]);
  assert.equal(tracker.sample("pc1", [outbound("a", "audio", 200, 20)]).audioSending, false);
  assert.equal(tracker.sample("pc1", [outbound("a", "audio", 50, 5)]).audioSending, false);
});

test("Audio dan video pada peer connection berbeda digabung", () => {
  const tracker = new MeetTracker();
  tracker.sample("audio-pc", [outbound("a", "audio", 10, 1)]);
  tracker.sample("video-pc", [outbound("v", "video", 10, 1)]);
  tracker.sample("audio-pc", [outbound("a", "audio", 20, 2)]);
  tracker.sample("video-pc", [outbound("v", "video", 20, 2)]);
  assert.deepEqual(tracker.getState(), { audioSending: true, videoSending: true });
  tracker.remove("audio-pc");
  assert.deepEqual(tracker.getState(), { audioSending: false, videoSending: true });
});

test("RTCStatsReport dan inbound RTP ditangani tanpa false positive", () => {
  const tracker = new MeetTracker();
  const report = new Map([["x", outbound("x", "video", 1)], ["in", { type: "inbound-rtp", kind: "audio", bytesReceived: 100 }]]);
  tracker.sample("pc", report);
  assert.equal(tracker.sample("pc", report).videoSending, false);
});
