const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const { execFileSync } = require("node:child_process");

const extension = path.resolve(__dirname, "../../src/Extension");

test("Build menghasilkan tiga paket browser yang valid", () => {
  execFileSync(process.execPath, [path.join(extension, "build.cjs")], { stdio: "pipe" });
  for (const browser of ["chrome", "edge", "firefox"]) {
    const dir = path.join(extension, "dist", browser);
    const manifest = JSON.parse(fs.readFileSync(path.join(dir, "manifest.json"), "utf8"));
    assert.equal(manifest.manifest_version, 3);
    for (const file of ["config.js", "browser-utils.js", "meet-tracker.js", "snapshot-store.js", "background.js", "meet-main.js", "meet-bridge.js"]) {
      assert.equal(fs.existsSync(path.join(dir, file)), true, `${browser}/${file}`);
    }
    const config = fs.readFileSync(path.join(dir, "config.js"), "utf8");
    assert.match(config, new RegExp(`browser: "${browser}"`));
  }
});
