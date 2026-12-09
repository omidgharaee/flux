const { spawnSync } = require("node:child_process");
const fs = require("node:fs");
const path = require("node:path");
const assert = require("node:assert/strict");

const root = path.resolve("artifacts/Flux");
const host = path.join(root, "BrowserBridge", "DownloadManager.BrowserBridge.exe");
const message = Buffer.from(JSON.stringify({ url: "file:///not-allowed", filename: "test" }));
const size = Buffer.alloc(4);
size.writeInt32LE(message.length);
const result = spawnSync(host, [], { input: Buffer.concat([size, message]), windowsHide: true, timeout: 15000 });
assert.equal(result.status, 0, result.error?.message || result.stderr.toString());
const length = result.stdout.readInt32LE(0);
assert.equal(JSON.parse(result.stdout.subarray(4, 4 + length)).accepted, false);
assert.equal(fs.readFileSync(path.join(root, "BrowserExtension", "background.js"), "utf8"), fs.readFileSync("browser-extension/background.js", "utf8"));
console.log("PASS published native host rejects unsupported URLs and includes the current extension");
