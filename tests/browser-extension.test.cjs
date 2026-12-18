const fs = require("node:fs");
const vm = require("node:vm");
const assert = require("node:assert/strict");

function createExtensionHarness() {
  const calls = [];
  const listeners = {
    downloadCreated: null,
    beforeRequest: null,
    beforeSendHeaders: null,
    headersReceived: null,
    tabRemoved: null,
    runtimeMessage: null
  };
  let nextPortBehavior = null;

  const chrome = {
    downloads: {
      onCreated: { addListener: f => { listeners.downloadCreated = f; } },
      pause: async id => { calls.push(["pause", id]); },
      resume: async id => { calls.push(["resume", id]); },
      cancel: async id => { calls.push(["cancel", id]); }
    },
    webRequest: {
      onBeforeRequest: { addListener: f => { listeners.beforeRequest = f; } },
      onBeforeSendHeaders: { addListener: f => { listeners.beforeSendHeaders = f; } },
      onHeadersReceived: { addListener: f => { listeners.headersReceived = f; } }
    },
    tabs: {
      sendMessage: async (tabId, message, options) => {
        calls.push(["selection", tabId, message.action, options.frameId]);
        return listeners.selection;
      },
      onRemoved: { addListener: f => { listeners.tabRemoved = f; } }
    },
    contextMenus: {
      create: options => { listeners[options.contexts.includes("selection") ? "selectionMenu" : "menu"] = options; },
      onClicked: { addListener: f => { listeners.menuClick = f; } }
    },
    runtime: {
      onInstalled: { addListener: f => { listeners.installed = f; } },
      onMessage: { addListener: f => { listeners.runtimeMessage = f; } },
      connectNative: name => {
        calls.push(["connect", name]);
        let onMsg = null;
        let onDisc = null;
        const port = {
          onMessage: { addListener: f => { onMsg = f; } },
          onDisconnect: { addListener: f => { onDisc = f; } },
          postMessage: message => {
            calls.push(["message", message]);
            if (nextPortBehavior) {
              const fn = nextPortBehavior;
              nextPortBehavior = null;
              queueMicrotask(() => fn({ port, message, emitMessage: m => onMsg && onMsg(m), emitDisconnect: () => onDisc && onDisc() }));
            }
          },
          disconnect: () => { calls.push(["disconnect"]); }
        };
        listeners.lastPort = { emitMessage: m => onMsg && onMsg(m), emitDisconnect: () => onDisc && onDisc() };
        return port;
      }
    }
  };

  vm.runInNewContext(
    fs.readFileSync("browser-extension/background.js", "utf8"),
    { chrome, URL, setTimeout, clearTimeout, Promise }
  );

  return {
    calls,
    listeners,
    setNativeResponse(fn) {
      nextPortBehavior = fn;
    },
    sendContentMessage(message, tabId = 7) {
      return new Promise(resolve => {
        listeners.runtimeMessage(message, { tab: { id: tabId } }, resolve);
      });
    }
  };
}

async function exercise(item, outcome) {
  const harness = createExtensionHarness();
  harness.listeners.downloadCreated(item);
  await new Promise(resolve => setImmediate(resolve));
  if (outcome === "accept") { harness.listeners.lastPort.emitMessage({ accepted: true }); harness.listeners.lastPort.emitDisconnect(); }
  if (outcome === "reject") harness.listeners.lastPort.emitMessage({ accepted: false });
  if (outcome === "disconnect") harness.listeners.lastPort.emitDisconnect();
  await new Promise(resolve => setImmediate(resolve));
  return { calls: harness.calls };
}

(async () => {
  const menu = createExtensionHarness();
  menu.listeners.installed();
  assert.equal(menu.listeners.menu.title, "Download with Flux");
  assert.deepEqual([...menu.listeners.menu.contexts], ["link"]);
  const click = { menuItemId: menu.listeners.menu.id, linkUrl: "https://cdn.example.org/get?id=2", pageUrl: "https://example.org/page#part" };
  menu.listeners.menuClick({ ...click, menuItemId: "another" });
  menu.listeners.menuClick({ ...click, linkUrl: "file:///example" });
  assert.equal(menu.calls.length, 0);
  menu.setNativeResponse(({ emitMessage }) => emitMessage({ accepted: true }));
  menu.listeners.menuClick(click);
  await new Promise(resolve => setImmediate(resolve));
  const payload = menu.calls.find(c => c[0] === "message")[1];
  assert.equal(payload.url, click.linkUrl);
  assert.equal(payload.referrer, "https://example.org/page");
  assert.equal(payload.action, "openMedia");
  assert.ok(!menu.calls.some(c => ["pause", "cancel", "resume"].includes(c[0])));
  console.log("PASS Download with Flux link context menu");
  assert.equal(menu.listeners.selectionMenu.title, "Download All Links with Flux");
  menu.listeners.selection = ["https://a.test/X.zip#one", "https://a.test/X.zip", "file:///test", "https://user:pass@host/", "https://a.test/get?x=1&y=2"];
  menu.setNativeResponse(({ emitMessage }) => emitMessage({ accepted: true }));
  await menu.listeners.menuClick({menuItemId: menu.listeners.selectionMenu.id, frameId: 3, frameUrl:"https://site.test/path#id"}, {id:12});
  assert.deepEqual(menu.calls.find(c => c[0] === "selection"), ["selection",12,"fluxSelectedLinks",3]);
  const batch = menu.calls.filter(c => c[0] === "message").at(-1)[1];
  assert.equal(batch.action,"openBatch");
  assert.equal(batch.referrer,"https://site.test/path");
  assert.deepEqual([...batch.links], ["https://a.test/X.zip", "https://a.test/get?x=1&y=2"]);
  console.log("PASS selected links route by frame, filter and deduplicate");

  const item = { id: 42, url: "https://example.com/file.zip", filename: "file.zip" };
  let result = await exercise(item, "accept");
  assert.equal(result.calls.filter(c => c[0] === "pause").length, 1);
  assert.equal(result.calls.filter(c => c[0] === "cancel").length, 1);
  assert.equal(result.calls.filter(c => c[0] === "resume").length, 0);
  for (const outcome of ["reject", "disconnect"]) {
    result = await exercise(item, outcome);
    assert.equal(result.calls.filter(c => c[0] === "cancel").length, 0);
    assert.equal(result.calls.filter(c => c[0] === "resume").length, 1);
  }
  for (const skipped of [{ ...item, url: "blob:abc" }, { ...item, incognito: true }, { ...item, byExtensionId: "other" }]) {
    result = await exercise(skipped);
    assert.deepEqual(result.calls, []);
  }

  // Test webRequest video sniffing, segment noise filtering, navigation cleanup, probeMedia, and openMedia
  const ext = createExtensionHarness();
  const tabId = 15;

  ext.listeners.beforeRequest({ tabId, type: "main_frame", url: "https://videos.example.com/watch/1" });
  // Should ignore tiny chunk, .m4s, range chunk, googlevideo
  ext.listeners.beforeRequest({ tabId, type: "xmlhttprequest", url: "https://cdn.example.com/seg-1.m4s" });
  ext.listeners.beforeRequest({ tabId, type: "xmlhttprequest", url: "https://cdn.example.com/seg-2.ts?range=0-1000" });
  ext.listeners.beforeRequest({ tabId, type: "media", url: "https://r1---sn.googlevideo.com/videoplayback?id=1" });
  ext.listeners.headersReceived({
    tabId,
    type: "media",
    url: "https://cdn.example.com/tiny.mp4",
    responseHeaders: [
      { name: "Content-Type", value: "video/mp4" },
      { name: "Content-Length", value: "4096" }
    ]
  });

  // Should accept master.m3u8, manifest.mpd, large direct formats (mp4, mkv, webm, mov, flv), and extensionless video MIME
  ext.listeners.beforeRequest({ tabId, type: "xmlhttprequest", url: "https://cdn.example.com/hls/master.m3u8" });
  ext.listeners.beforeRequest({ tabId, type: "xmlhttprequest", url: "https://cdn.example.com/dash/manifest.mpd" });
  ext.listeners.headersReceived({
    tabId,
    type: "media",
    url: "https://cdn.example.com/video-1080.mkv",
    responseHeaders: [
      { name: "Content-Type", value: "video/x-matroska" },
      { name: "Content-Length", value: "5242880" }
    ]
  });
  ext.listeners.headersReceived({
    tabId,
    type: "media",
    url: "https://cdn.example.com/stream?id=99",
    responseHeaders: [
      { name: "Content-Type", value: "video/webm" },
      { name: "Content-Length", value: "2097152" }
    ]
  });
  ext.listeners.beforeSendHeaders({
    tabId,
    type: "xmlhttprequest",
    url: "https://cdn.example.com/hls/master.m3u8",
    requestHeaders: [{ name: "Referer", value: "https://videos.example.com/watch/1" }]
  });

  const sniffed = await ext.sendContentMessage({ type: "flux-get-sniffed" }, tabId);
  assert.equal(sniffed.streams.find(s => s.url.endsWith(".mpd")).kind, "dash");
  assert.equal(sniffed.streams.find(s => s.url.endsWith(".m3u8")).kind, "hls");
  const sniffedUrls = sniffed.streams.map(c => c.url);
  assert.ok(sniffedUrls.includes("https://cdn.example.com/hls/master.m3u8"));
  assert.ok(sniffedUrls.includes("https://cdn.example.com/dash/manifest.mpd"));
  assert.ok(sniffedUrls.includes("https://cdn.example.com/video-1080.mkv"));
  assert.ok(sniffedUrls.includes("https://cdn.example.com/stream?id=99"));
  assert.ok(!sniffedUrls.some(u => u.includes("seg-1.m4s") || u.includes("googlevideo.com") || u.includes("tiny.mp4") || u.includes("range=")));

  let probedPayload = null;
  ext.setNativeResponse(({ message, emitMessage, emitDisconnect }) => {
    probedPayload = message;
    emitMessage({
      accepted: true,
      ok: true,
      title: "Sample Clip",
      mediaUrl: "https://cdn.example.com/hls/master.m3u8",
      choices: [
        { id: "hls:1080", label: "1080p · MP4", size: null, fileExtension: ".mp4" },
        { id: "mp3", label: "MP3 · Audio only", size: null, fileExtension: ".mp3" }
      ]
    });
    emitDisconnect();
  });

  const probeRes = await ext.sendContentMessage({
    type: "flux-probe-media",
    url: "https://videos.example.com/watch/1",
    pageUrl: "https://videos.example.com/watch/1",
    title: "Sample Clip",
    referrer: "https://videos.example.com/watch/1",
    candidates: [{ url: "https://cdn.example.com/hls/master.m3u8" }, { url: "https://cdn.example.com/fallback.flv" }]
  }, tabId);

  assert.equal(probeRes.ok, true);
  assert.equal(probeRes.choices.length, 2);
  assert.equal(probedPayload.action, "probeMedia");
  assert.ok(probedPayload.candidates.some(c => c.url === "https://cdn.example.com/video-1080.mkv"));
  assert.ok(probedPayload.candidates.some(c => c.url === "https://cdn.example.com/fallback.flv"));

  let openedPayload = null;
  ext.setNativeResponse(({ message, emitMessage, emitDisconnect }) => {
    openedPayload = message;
    emitMessage({ accepted: true });
    emitDisconnect();
  });

  const openRes = await ext.sendContentMessage({
    type: "flux-open-media",
    url: "https://cdn.example.com/hls/master.m3u8",
    filename: "Sample Clip.mp3",
    referrer: "https://videos.example.com/watch/1",
    mediaChoice: "mp3",
    mediaTitle: "Sample Clip",
    choices: probeRes.choices
  }, tabId);

  assert.equal(openRes.accepted, true);
  assert.equal(openedPayload.action, "openMedia");
  assert.equal(openedPayload.mediaChoice, "mp3");
  assert.equal(openedPayload.referrer, "https://videos.example.com/watch/1");

  // Navigating main_frame or closing tab clears sniffed URLs
  ext.listeners.beforeRequest({ tabId, type: "main_frame", url: "https://videos.example.com/watch/2" });
  const afterNav = await ext.sendContentMessage({ type: "flux-get-sniffed" }, tabId);
  assert.equal(afterNav.streams.length, 0);

  // Split Instagram/Meta CDN streams: byte-ranged .mp4 video + audio/mp4 audio track on .mp4 URL
  ext.listeners.beforeRequest({
    tabId,
    type: "xmlhttprequest",
    url: "https://scontent.cdninstagram.com/v/t16/f2/reel-video.mp4?bytestart=0&byteend=524287"
  });
  ext.listeners.beforeRequest({
    tabId,
    type: "xmlhttprequest",
    url: "https://scontent.cdninstagram.com/v/t16/f2/reel-audio.mp4?bytestart=0&byteend=65535"
  });
  ext.listeners.headersReceived({
    tabId,
    statusCode: 206,
    url: "https://scontent.cdninstagram.com/v/t16/f2/reel-audio.mp4?bytestart=0&byteend=65535",
    responseHeaders: [
      { name: "Content-Type", value: "audio/mp4" },
      { name: "Content-Range", value: "bytes 0-65535/245000" }
    ]
  });
  ext.listeners.headersReceived({
    tabId,
    statusCode: 206,
    url: "https://scontent.cdninstagram.com/v/t16/f2/reel-video.mp4?bytestart=0&byteend=524287",
    responseHeaders: [
      { name: "Content-Type", value: "video/mp4" },
      { name: "Content-Range", value: "bytes 0-524287/1850000" }
    ]
  });

  const igSniffed = await ext.sendContentMessage({ type: "flux-get-sniffed" }, tabId);
  const igVideoEntry = igSniffed.streams.find(s => s.url.includes("reel-video.mp4"));
  const igAudioEntry = igSniffed.streams.find(s => s.url.includes("reel-audio.mp4"));
  assert.ok(igVideoEntry && !igVideoEntry.url.includes("bytestart"), "Normalized video URL should strip bytestart/byteend");
  assert.ok(igAudioEntry && !igAudioEntry.url.includes("bytestart"), "Normalized audio URL should strip bytestart/byteend");
  assert.equal(igAudioEntry.kind, "audio", "audio/mp4 on .mp4 URL must be classified as audio");

  let igProbedPayload = null;
  ext.setNativeResponse(({ message, emitMessage, emitDisconnect }) => {
    igProbedPayload = message;
    emitMessage({ ok: true, title: "Reel", mediaUrl: message.url, choices: [] });
    emitDisconnect();
  });
  await ext.sendContentMessage({
    type: "flux-probe-media",
    url: "https://www.instagram.com/reels/Dfm7bEoPH-c/",
    pageUrl: "https://www.instagram.com/reels/Dfm7bEoPH-c/",
    title: "Instagram",
    candidates: []
  }, tabId);
  assert.ok(igProbedPayload.candidates.some(c => c.url.endsWith("reel-audio.mp4") && c.mimeType === "audio/mp4"), "Probe must forward audio/mp4 candidate");
  assert.ok(igProbedPayload.candidates.some(c => c.url.endsWith("reel-video.mp4") && c.mimeType === "video/mp4"), "Probe must forward video/mp4 candidate");

  console.log("PASS browser extension handoff, video sniffing, media probe, openMedia and cancellation");

  await exerciseContentScript();
  console.log("PASS content script video detection, quality menu, MP3 selection and YouTube embed normalization");
})().catch(error => { console.error(error); process.exitCode = 1; });

async function exerciseContentScript() {
  const createClassList = el => {
    const set = new Set();
    return {
      _syncFromString(str) {
        set.clear();
        for (const part of String(str || "").split(/\s+/).filter(Boolean)) set.add(part);
      },
      add(...tokens) { for (const t of tokens) set.add(t); el._className = [...set].join(" "); },
      remove(...tokens) { for (const t of tokens) set.delete(t); el._className = [...set].join(" "); },
      toggle(token, force) {
        const has = force !== undefined ? Boolean(force) : !set.has(token);
        if (has) set.add(token); else set.delete(token);
        el._className = [...set].join(" ");
        return has;
      },
      contains(token) { return set.has(token); }
    };
  };

  const makeEl = (tag, opts = {}) => {
    const el = {
      tagName: String(tag || "div").toUpperCase(),
      id: "",
      _className: "",
      style: {},
      attributes: new Map(Object.entries(opts.attrs || {})),
      children: [],
      parentNode: null,
      isConnected: Boolean(opts.connected),
      listeners: new Map(),
      textContent: opts.textContent || "",
      src: opts.src || "",
      currentSrc: opts.currentSrc || "",
      offsetWidth: opts.offsetWidth ?? 96,
      offsetHeight: opts.offsetHeight ?? 30,
      rect: opts.rect || { left: 100, top: 80, right: 740, bottom: 440, width: 640, height: 360 },
      setAttribute(k, v) { this.attributes.set(k, String(v)); if (k === "id") this.id = String(v); },
      getAttribute(k) { return this.attributes.has(k) ? this.attributes.get(k) : null; },
      appendChild(child) {
        child.parentNode = this;
        const mark = node => {
          node.isConnected = this.isConnected || this === shadowRoot;
          for (const c of node.children) mark(c);
        };
        mark(child);
        this.children.push(child);
        return child;
      },
      remove() {
        if (this.parentNode) {
          this.parentNode.children = this.parentNode.children.filter(c => c !== this);
        }
        this.isConnected = false;
      },
      addEventListener(type, fn) {
        if (!this.listeners.has(type)) this.listeners.set(type, []);
        this.listeners.get(type).push(fn);
      },
      dispatch(type) {
        const evt = { type, preventDefault() {}, stopPropagation() {} };
        for (const fn of this.listeners.get(type) || []) fn(evt);
      },
      getBoundingClientRect() { return this.rect; },
      querySelectorAll(sel) {
        const out = [];
        const walk = node => {
          for (const c of node.children) {
            if ((sel.startsWith(".") && c.classList.contains(sel.slice(1))) ||
                c.tagName === sel.toUpperCase()) {
              out.push(c);
            }
            walk(c);
          }
        };
        walk(this);
        return out;
      },
      querySelector(sel) { return this.querySelectorAll(sel)[0] || null; }
    };
    el.classList = createClassList(el);
    Object.defineProperty(el, "className", {
      get() { return el._className; },
      set(v) { el._className = String(v || ""); el.classList._syncFromString(el._className); }
    });
    let shadowRoot = null;
    el.attachShadow = () => {
      shadowRoot = makeEl("#shadow", { connected: true });
      el.shadowRoot = shadowRoot;
      return shadowRoot;
    };
    return el;
  };

  async function runPage({ pageUrl, host, path, title, sources, perfUrls, origin, requireSeedRetry, watchHtml, jsonScripts }) {
    const docEl = makeEl("html", { connected: true });
    const srcEls = (sources || []).map(s => makeEl("source", {
      attrs: { src: s.src, type: s.type || "video/mp4", label: s.label || "", "data-res": s.res || "" }
    }));
    const bigVideo = makeEl("video", {
      connected: true,
      rect: { left: 40, top: 60, right: 680, bottom: 420, width: 640, height: 360 }
    });
    for (const s of srcEls) bigVideo.appendChild(s);
    const tinyVideo = makeEl("video", {
      connected: true,
      rect: { left: 0, top: 0, right: 80, bottom: 50, width: 80, height: 50 }
    });

    const sentMessages = [];
    const fetchCalls = [];
    const chromeMock = {
      runtime: {
        lastError: null,
        sendMessage(payload, cb) {
          sentMessages.push(payload);
          if (payload.type === "flux-probe-media") {
            if (requireSeedRetry && !payload.seed) {
              cb({ accepted: true, ok: false, error: "YouTube blocked this request or requires sign-in." });
              return;
            }
            cb({
              accepted: true,
              ok: true,
              title: payload.title,
              mediaUrl: payload.candidates?.[0]?.url || payload.url,
              choices: [
                { id: "direct:0", label: "720p · WEBM", size: 12582912, url: "https://cdn.site/720.webm", fileExtension: ".webm" },
                { id: "mp3", label: "MP3 · Audio only", size: null, url: "https://cdn.site/720.webm", fileExtension: ".mp3" }
              ]
            });
            return;
          }
          if (payload.type === "flux-open-media") {
            cb({ accepted: true });
          }
        }
      }
    };

    let requestSelection;
    chromeMock.runtime.onMessage = { addListener: callback => { requestSelection = callback; } };
    const scriptEls = (jsonScripts || []).map(textContent => makeEl("script", { textContent }));
    const documentMock = {
      documentElement: docEl,
      title,
      fullscreenElement: null,
      createElement: tag => makeEl(tag),
      createElementNS: (_ns, tag) => makeEl(tag),
      addEventListener() {},
      querySelectorAll: sel => sel === "video" ? [bigVideo, tinyVideo] : sel === 'script[type="application/json"]' ? scriptEls : [],
      querySelector: () => null
    };

    const windowMock = {
      location: { href: pageUrl, origin: origin || `https://${host}`, hostname: host, pathname: path },
      innerWidth: 1280,
      innerHeight: 720,
      getComputedStyle: () => ({ display: "block", visibility: "visible", opacity: "1" }),
      addEventListener() {}
    };
    windowMock.window = windowMock;

    const fetchMock = async (reqUrl, init) => {
      fetchCalls.push({ reqUrl, init });
      return { ok: Boolean(watchHtml), text: async () => watchHtml || "" };
    };

    vm.runInNewContext(fs.readFileSync("browser-extension/content.js", "utf8"), {
      window: windowMock,
      document: documentMock,
      location: windowMock.location,
      chrome: chromeMock, NodeFilter: {SHOW_TEXT:4},
      fetch: fetchMock,
      URL,
      Set,
      Map,
      RegExp,
      MutationObserver: class { observe() {} },
      requestAnimationFrame: fn => setImmediate(fn),
      setInterval: () => 1,
      performance: { getEntriesByType: () => (perfUrls || []).map(name => ({ name, initiatorType: "xmlhttprequest" })) }
    });

    const anchors = ["before","first","second","after"].map(name => ({href:"https://site.test/" + name}));
    const range = {
      commonAncestorContainer: { nodeType: 1, closest: () => null, querySelectorAll: () => anchors },
      intersectsNode: a => a === anchors[1] || a === anchors[2],
      cloneContents: () => ({querySelectorAll: () => []})
    };
    documentMock.createTreeWalker = () => ({nextNode: () => false});
    windowMock.getSelection = () => ({rangeCount: 1, getRangeAt: () => range});
    let selected;
    requestSelection({action:"fluxSelectedLinks"}, null, urls => { selected = urls; });
    assert.deepEqual([...selected], [anchors[1].href, anchors[2].href]);
    const overlay = docEl.children.find(c => c.id === "flux-dm-video-overlay");
    assert.ok(overlay, "Overlay host not mounted");
    const pills = overlay.shadowRoot.querySelectorAll(".flux-pill");
    assert.equal(pills.length, 1, "Expected pill only for visible >=180x100 video");
    assert.ok(pills[0].querySelector(".flux-app-icon"), "Expected Flux app icon inside pill button");

    pills[0].dispatch("click");
    await new Promise(resolve => setTimeout(resolve, 15));

    const choices = overlay.shadowRoot.querySelectorAll(".flux-choice");
    assert.equal(choices.length, 2, "Expected 720p WEBM and MP3 choices in dropdown");

    choices[1].dispatch("click");
    await new Promise(resolve => setImmediate(resolve));

    return { sentMessages, fetchCalls };
  }

  const generic = await runPage({
    pageUrl: "https://media.site/watch/clip",
    host: "media.site",
    path: "/watch/clip",
    title: "Demo Clip",
    sources: [{ src: "https://cdn.site/720.webm", type: "video/webm", label: "720p", res: "720" }],
    perfUrls: ["https://cdn.site/hls/master.m3u8", "https://r1.googlevideo.com/chunk"]
  });
  assert.equal(generic.sentMessages[0].type, "flux-probe-media");
  assert.ok(generic.sentMessages[0].candidates.some(c => c.url === "https://cdn.site/hls/master.m3u8"));
  assert.ok(generic.sentMessages[0].candidates.some(c => c.url === "https://cdn.site/720.webm"));
  assert.ok(!generic.sentMessages[0].candidates.some(c => c.url.includes("googlevideo.com")));
  assert.equal(generic.sentMessages[1].type, "flux-open-media");
  assert.equal(generic.sentMessages[1].mediaChoice, "mp3");
  assert.equal(generic.sentMessages[1].filename, "Demo Clip.mp3");

  const ytEmbed = await runPage({
    pageUrl: "https://www.youtube.com/embed/dQw4w9WgXcQ?autoplay=1",
    host: "www.youtube.com",
    path: "/embed/dQw4w9WgXcQ",
    title: "Test Embed - YouTube",
    sources: []
  });
  assert.equal(ytEmbed.sentMessages[0].type, "flux-probe-media");
  assert.equal(ytEmbed.sentMessages[0].url, "https://www.youtube.com/watch?v=dQw4w9WgXcQ");

  const manyAdaptive = [];
  for (let i = 0; i < 70; i++) {
    manyAdaptive.push({ itag: 300 + i, mimeType: "video/mp4", height: 1080, bitrate: 1000000 + i, url: `https://fixture.googlevideo.com/videoplayback?itag=${300 + i}` });
  }
  manyAdaptive.push({ itag: 251, mimeType: "audio/webm", bitrate: 160000, audioChannels: 2, url: "https://fixture.googlevideo.com/videoplayback?itag=251" });
  const ytLoginSeed = await runPage({
    pageUrl: "https://www.youtube.com/watch?v=dQw4w9WgXcQ",
    host: "www.youtube.com",
    path: "/watch",
    title: "Logged In Clip - YouTube",
    sources: [],
    requireSeedRetry: true,
    watchHtml: `<script>ytcfg.set({"jsUrl":"/s/player/fixture/base.js"});var ytInitialPlayerResponse=${JSON.stringify({
      playabilityStatus: { status: "OK" },
      videoDetails: { videoId: "dQw4w9WgXcQ", title: "Logged In Clip" },
      streamingData: { adaptiveFormats: manyAdaptive }
    })};</script>`
  });
  assert.equal(ytLoginSeed.fetchCalls.length, 1);
  assert.equal(ytLoginSeed.fetchCalls[0].init.credentials, "include");
  assert.equal(ytLoginSeed.sentMessages[0].type, "flux-probe-media");
  assert.equal(ytLoginSeed.sentMessages[0].seed, undefined);
  assert.equal(ytLoginSeed.sentMessages[1].type, "flux-probe-media");
  assert.equal(ytLoginSeed.sentMessages[1].seed.videoId, "dQw4w9WgXcQ");
  assert.equal(ytLoginSeed.sentMessages[1].seed.jsUrl, "/s/player/fixture/base.js");
  assert.ok(ytLoginSeed.sentMessages[1].seed.adaptiveFormats.some(f => f.itag === 251), "Audio format was dropped when >64 adaptive formats existed");
  assert.equal(ytLoginSeed.sentMessages[2].type, "flux-open-media");

  const igDashXml =
    '<MPD type="static"><Period>' +
    '<AdaptationSet mimeType="video/mp4"><Representation id="v1" height="1080"><BaseURL>https://scontent.cdninstagram.com/v1080.mp4</BaseURL></Representation></AdaptationSet>' +
    '<AdaptationSet mimeType="audio/mp4"><Representation id="a1"><BaseURL>https://scontent.cdninstagram.com/a128.mp4</BaseURL></Representation></AdaptationSet>' +
    '</Period></MPD>';
  const igPage = await runPage({
    pageUrl: "https://www.instagram.com/reels/Dfm7bEoPH-c/",
    host: "www.instagram.com",
    path: "/reels/Dfm7bEoPH-c/",
    title: "Instagram Reel",
    sources: [],
    jsonScripts: [JSON.stringify({
      shortcode: "Dfm7bEoPH-c",
      video_dash_manifest: igDashXml,
      video_versions: [{ url: "https://scontent.cdninstagram.com/v720.mp4?bytestart=0&byteend=999", height: 720 }]
    })]
  });
  assert.equal(igPage.sentMessages[0].type, "flux-probe-media");
  assert.ok(igPage.sentMessages[0].candidates.some(c => c.url === "https://scontent.cdninstagram.com/a128.mp4" && c.mimeType === "audio/mp4"),
    "Instagram inline DASH audio BaseURL must be collected");
  assert.ok(igPage.sentMessages[0].candidates.some(c => c.url === "https://scontent.cdninstagram.com/v1080.mp4" && c.mimeType === "video/mp4" && c.height === 1080),
    "Instagram inline DASH video BaseURL must be collected");
  assert.ok(igPage.sentMessages[0].candidates.some(c => c.url === "https://scontent.cdninstagram.com/v720.mp4" && c.height === 720),
    "Instagram video_versions URL should normalize byte-range parameters");

  // Verify thumbnail hover previews (Google Search, YouTube homepage/sidebar, link-wrapped thumbnails,
  // and compact muted preview loops) do not render a floating Download button, while real players do.
  function countPillsOnPage({ pageUrl, host, path, videos }) {
    const docEl = makeEl("html", { connected: true });
    const documentMock = {
      documentElement: docEl,
      title: "Preview Filter Test",
      fullscreenElement: null,
      createElement: tag => makeEl(tag),
      createElementNS: (_ns, tag) => makeEl(tag),
      addEventListener() {},
      querySelectorAll: sel => sel === "video" ? videos : [],
      querySelector: () => null
    };
    const windowMock = {
      location: { href: pageUrl, origin: `https://${host}`, hostname: host, pathname: path },
      innerWidth: 1280,
      innerHeight: 720,
      getComputedStyle: () => ({ display: "block", visibility: "visible", opacity: "1" }),
      addEventListener() {}
    };
    windowMock.window = windowMock;

    vm.runInNewContext(fs.readFileSync("browser-extension/content.js", "utf8"), {
      window: windowMock,
      document: documentMock,
      location: windowMock.location,
      chrome: { runtime: { lastError: null, sendMessage(_p, cb) { cb({ accepted: false, ok: false }); } } },
      fetch: async () => ({ ok: false, text: async () => "" }),
      URL, Set, Map, RegExp,
      MutationObserver: class { observe() {} },
      requestAnimationFrame: fn => fn(),
      setInterval: () => 1,
      performance: { getEntriesByType: () => [] }
    });
    const overlay = docEl.children.find(c => c.id === "flux-dm-video-overlay");
    return overlay.shadowRoot.querySelectorAll(".flux-pill").filter(b => b.style.display !== "none").length;
  }

  // 1. Google Search hover preview video (320x180)
  const googlePreview = makeEl("video", {
    connected: true,
    src: "https://encrypted-vtbn0.gstatic.com/video?q=tbn:ANd9GcTest",
    rect: { left: 100, top: 100, right: 420, bottom: 280, width: 320, height: 180 }
  });
  assert.equal(countPillsOnPage({
    pageUrl: "https://www.google.com/search?q=music+video",
    host: "www.google.com",
    path: "/search",
    videos: [googlePreview]
  }), 0, "Should not show Download pill on Google Search video hover previews");

  // 2. YouTube homepage hover preview
  const ytHomePreview = makeEl("video", {
    connected: true,
    rect: { left: 50, top: 80, right: 410, bottom: 282, width: 360, height: 202 }
  });
  assert.equal(countPillsOnPage({
    pageUrl: "https://www.youtube.com/",
    host: "www.youtube.com",
    path: "/",
    videos: [ytHomePreview]
  }), 0, "Should not show Download pill on YouTube homepage thumbnails");

  // 3. YouTube watch page: main player shown, sidebar ytd-video-preview hidden
  const ytMainPlayer = makeEl("video", {
    connected: true,
    rect: { left: 24, top: 70, right: 904, bottom: 565, width: 880, height: 495 }
  });
  const ytPreviewWrapper = makeEl("ytd-video-preview", { connected: true });
  const ytSidebarPreview = makeEl("video", {
    connected: true,
    rect: { left: 930, top: 120, right: 1250, bottom: 300, width: 320, height: 180 }
  });
  ytPreviewWrapper.appendChild(ytSidebarPreview);
  assert.equal(countPillsOnPage({
    pageUrl: "https://www.youtube.com/watch?v=VjecdzsBA_M",
    host: "www.youtube.com",
    path: "/watch",
    videos: [ytMainPlayer, ytSidebarPreview]
  }), 1, "Expected pill only on YouTube main player, not sidebar hover preview");

  // 4. Generic site: link-wrapped thumbnail, compact muted preview loop, small uncontrolled video -> hidden;
  //    real player & small controlled video -> shown.
  const linkWrap = makeEl("a", { connected: true, attrs: { href: "/watch/123" } });
  const linkThumb = makeEl("video", {
    connected: true,
    rect: { left: 20, top: 20, right: 380, bottom: 220, width: 360, height: 200 }
  });
  linkWrap.appendChild(linkThumb);

  const mutedLoopThumb = makeEl("video", {
    connected: true,
    attrs: { muted: "", loop: "", autoplay: "" },
    rect: { left: 20, top: 240, right: 380, bottom: 440, width: 360, height: 200 }
  });
  mutedLoopThumb.muted = true;
  mutedLoopThumb.loop = true;
  mutedLoopThumb.autoplay = true;

  const controlledSmall = makeEl("video", {
    connected: true,
    attrs: { controls: "" },
    rect: { left: 420, top: 20, right: 640, bottom: 150, width: 220, height: 130 }
  });
  controlledSmall.controls = true;

  const realPlayer = makeEl("video", {
    connected: true,
    rect: { left: 420, top: 180, right: 1060, bottom: 540, width: 640, height: 360 }
  });

  assert.equal(countPillsOnPage({
    pageUrl: "https://videos.example.com/gallery",
    host: "videos.example.com",
    path: "/gallery",
    videos: [linkThumb, mutedLoopThumb, controlledSmall, realPlayer]
  }), 2, "Expected pills only on real player and controlled video, not thumbnail previews");
}
