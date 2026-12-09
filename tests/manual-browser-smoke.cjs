// Run the desktop app first, then decline the sample request in its window.
const { spawn } = require("node:child_process");
const path = require("node:path");
const executable = path.resolve("src/DownloadManager.App/bin/Release/net10.0-windows10.0.19041.0/win-x64/BrowserBridge/DownloadManager.BrowserBridge.exe");
const child = spawn(executable, [], { windowsHide: true, stdio: ["pipe", "pipe", "inherit"] });
const message = Buffer.from(JSON.stringify({ url: "https://example.com/flux-test.bin", filename: "flux-test.bin" }));
const header = Buffer.alloc(4);
header.writeInt32LE(message.length);
child.stdin.write(Buffer.concat([header, message]));
let response = Buffer.alloc(0);
child.stdout.on("data", data => { response = Buffer.concat([response, data]); });
child.on("exit", code => {
  if (code || response.length < 4) { console.error("Bridge failed"); process.exitCode = 1; return; }
  const size = response.readInt32LE();
  const result = JSON.parse(response.subarray(4, 4 + size).toString());
  if (result.accepted !== false) { console.error("Expected decline"); process.exitCode = 1; return; }
  console.log("PASS browser request reached the desktop and was declined");
});
