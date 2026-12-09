// Local-only browser smoke test. The user must decline the Flux prompt when it appears.
const { spawn } = require("node:child_process");
const fs = require("node:fs");
const os = require("node:os");
const path = require("node:path");
const crypto = require("node:crypto");

(async () => {
  const url = process.argv[2];
  if (!url?.startsWith("http://127.0.0.1:")) throw Error("Expected a local fixture URL");
  const browser = "C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe";
  const profile = fs.mkdtempSync(path.join(os.tmpdir(), "flux-edge-test-"));
  const extension = path.join(profile, "extension");
  fs.cpSync(path.resolve("browser-extension"), extension, { recursive: true });
  const background = path.join(extension, "background.js");
  fs.writeFileSync(background, fs.readFileSync(background, "utf8").replace("  const url = item.finalUrl || item.url;", "  chrome.runtime.sendMessage({ observedDownload: item }).catch(() => {});\n  const url = item.finalUrl || item.url;"));
  fs.writeFileSync(path.join(extension, "probe.html"), '<html><body>pending<script src="probe.js"></script></body></html>');
  fs.writeFileSync(path.join(extension, "probe.js"), `window.observed = []; chrome.runtime.onMessage.addListener(m => { if (m.observedDownload) window.observed.push(m.observedDownload); }); document.body.textContent = "ready";`);
  const downloads = path.join(profile, "downloads");
  fs.mkdirSync(downloads);
  const processHandle = spawn(browser, ["--headless=new", "--disable-gpu", "--no-first-run", "--disable-background-networking",
    `--user-data-dir=${profile}`, "--remote-debugging-port=0", `--disable-extensions-except=${extension}`,
    `--load-extension=${extension}`, "about:blank"], { windowsHide: true, stdio: "ignore" });
  let ws;
  try {
    const devtoolsFile = path.join(profile, "DevToolsActivePort");
    for (let i = 0; i < 100 && !fs.existsSync(devtoolsFile); i++) await new Promise(r => setTimeout(r, 100));
    if (!fs.existsSync(devtoolsFile)) throw Error("Browser debugging endpoint did not start");
    const [port, endpoint] = fs.readFileSync(devtoolsFile, "utf8").trim().split("\n");
    ws = new WebSocket(`ws://127.0.0.1:${port}${endpoint}`);
    await new Promise((resolve, reject) => { ws.onopen = resolve; ws.onerror = reject; });
    let id = 0;
    const pending = new Map();
    let completed, completedState;
    const done = new Promise(resolve => { completed = resolve; });
    ws.onmessage = event => {
      const msg = JSON.parse(event.data);
      if (msg.id && pending.has(msg.id)) {
        const callbacks = pending.get(msg.id); pending.delete(msg.id);
        msg.error ? callbacks.reject(Error(msg.error.message)) : callbacks.resolve(msg.result);
      }
      if (msg.method === "Browser.downloadProgress" && ["completed", "canceled"].includes(msg.params.state)) { completedState = msg.params.state; completed(msg.params.state); }
    };
    const call = (method, params = {}, sessionId) => new Promise((resolve, reject) => {
      const request = ++id; pending.set(request, { resolve, reject });
      ws.send(JSON.stringify({ id: request, method, params, sessionId }));
    });
    await call("Browser.setDownloadBehavior", { behavior: "allow", downloadPath: downloads, eventsEnabled: true });
    const probe = await call("Target.createTarget", { url: "chrome-extension://bhcpnjjgcelccaoikjjjkhelmchpipje/probe.html" });
    const attached = await call("Target.attachToTarget", { targetId: probe.targetId, flatten: true });
    let probeResult = "pending";
    for (let i = 0; i < 50 && (!probeResult || probeResult === "pending"); i++) {
      const result = await call("Runtime.evaluate", { expression: "document.body && document.body.textContent", returnByValue: true }, attached.sessionId);
      probeResult = result.result.value;
      if (!probeResult || probeResult === "pending") await new Promise(r => setTimeout(r, 200));
    }
    if (probeResult !== "ready") throw Error("Extension probe failed: " + probeResult);
    await call("Target.createTarget", { url });
    let worker = false;
    for (let i = 0; i < 120; i++) {
      const targets = await call("Target.getTargets");
      if (targets.targetInfos.some(t => t.type === "service_worker" && t.url.includes("bhcpnjjgcelccaoikjjjkhelmchpipje"))) { worker = true; break; }
      await new Promise(r => setTimeout(r, 100));
    }
    if (!worker) throw Error("Browser did not load the unpacked extension");
    if (completedState) throw Error("Download finished before Flux could prompt");
    console.log("WAITING_FOR_DOWNLOAD_PROMPT");
    let timeout;
    const result = await Promise.race([done, new Promise((_, reject) => { timeout = setTimeout(() => reject(Error("No browser download completion")), 45000); })]);
    clearTimeout(timeout);
    if (result !== "completed") throw Error(`Browser download ${result}`);
    const files = fs.readdirSync(downloads);
    if (files.length !== 1) throw Error("Expected one completed browser download");
    const actual = crypto.createHash("sha256").update(fs.readFileSync(path.join(downloads, files[0]))).digest("hex");
    const expected = crypto.createHash("sha256").update(Buffer.from(await (await fetch(url)).arrayBuffer())).digest("hex");
    if (actual !== expected) throw Error("Downloaded bytes do not match fixture");
    const observed = await call("Runtime.evaluate", { expression: "JSON.stringify(window.observed)", returnByValue: true }, attached.sessionId);
    console.log("OBSERVED: " + observed.result.value);
    if (JSON.parse(observed.result.value).length === 0) throw Error("Extension did not receive the browser download event");
    console.log("PASS Edge extension, native host, Flux prompt and browser fallback");
    await Promise.race([call("Browser.close").catch(() => {}), new Promise(resolve => setTimeout(resolve, 500))]);
  } finally {
    try { ws?.close(); } catch { }
    if (!processHandle.killed) processHandle.kill();
    await new Promise(r => setTimeout(r, 1000));
    if (path.resolve(profile).startsWith(path.resolve(os.tmpdir()) + path.sep)) {
      try { fs.rmSync(profile, { recursive: true, force: true }); } catch { }
    }
  }
})().catch(error => { console.error(error.message); process.exitCode = 1; });
