const fs = require("node:fs");
const path = require("node:path");
const assert = require("node:assert/strict");

const root = __dirname;
const dist = path.join(root, "dist");
const browsers = ["chrome", "edge", "firefox"];
const shared = ["browser-utils.js", "meet-tracker.js", "snapshot-store.js", "background.js", "meet-main.js", "meet-bridge.js"];

fs.rmSync(dist, { recursive: true, force: true });
for (const browser of browsers) {
  const output = path.join(dist, browser);
  fs.mkdirSync(output, { recursive: true });
  const manifest = JSON.parse(fs.readFileSync(path.join(root, browser, "manifest.json"), "utf8"));
  assert.equal(manifest.manifest_version, 3);
  assert.deepEqual(manifest.permissions, ["tabs", "nativeMessaging", "storage"]);
  assert.equal(manifest.content_scripts.length, 2);
  assert.equal(manifest.content_scripts[0].world, "MAIN");
  assert.equal(manifest.content_scripts[0].matches[0], "https://meet.google.com/*");
  assert.equal(manifest.content_scripts[0].all_frames, false);
  assert.equal(JSON.stringify(manifest).includes("<all_urls>"), false);
  if (browser === "firefox") assert.equal(manifest.browser_specific_settings.gecko.strict_min_version, "128.0");
  else assert.equal(manifest.minimum_chrome_version, "111");
  fs.copyFileSync(path.join(root, browser, "manifest.json"), path.join(output, "manifest.json"));
  fs.copyFileSync(path.join(root, browser, "config.js"), path.join(output, "config.js"));
  if (browser !== "firefox") fs.copyFileSync(path.join(root, browser, "bootstrap.js"), path.join(output, "bootstrap.js"));
  for (const file of shared) fs.copyFileSync(path.join(root, "shared", file), path.join(output, file));
  for (const file of fs.readdirSync(output)) {
    if (file.endsWith(".js")) new Function(fs.readFileSync(path.join(output, file), "utf8"));
  }
}
console.log(`Ekstensi dibangun dan divalidasi: ${browsers.join(", ")}`);
