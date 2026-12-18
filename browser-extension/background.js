const NATIVE_HOST = "com.flux.downloadmanager";
const VIDEO_EXT_RE = /\.(mp4|m4v|mkv|webm|mov|avi|flv|f4v|wmv|asf|3gp|3g2|ogv|ogg|mpg|mpeg|m2v|ts|mts|m2ts|vob|rm|rmvb|divx|mxf)(?:$|[?#])/i;
const AUDIO_EXT_RE = /\.(mp3|m4a|aac|opus|ogg|wav|flac|weba|mp4a)(?:$|[?#])/i;
const HLS_EXT_RE = /\.m3u8(?:$|[?#])/i;
const SEGMENT_NOISE_RE = /(?:^|[/?&._-])(m4s|cmfv|cmfa)(?:$|[/?&#])|[?&](range|sq|itag)=|\/init\.mp4(?:$|[?#])|(chunk|seg(?:ment)?|frag(?:ment)?|part)[_-]?\d+\.(ts|m4s|mp4|webm|aac)(?:$|[?#])/i;

// Tab -> recent detected media URLs, plus pending request referer hints.
const tabMedia = new Map();
const requestReferers = new Map();

function normalizeMediaUrl(url) {
  if (!/^https?:\/\//i.test(url || "")) return url;
  try {
    const parsed = new URL(url);
    if (parsed.hostname !== "googlevideo.com" && !parsed.hostname.endsWith(".googlevideo.com")) {
      if (parsed.searchParams.has("bytestart") || parsed.searchParams.has("byteend")) {
        parsed.searchParams.delete("bytestart");
        parsed.searchParams.delete("byteend");
        return parsed.href;
      }
    }
  } catch { }
  return url;
}

function classifyUrl(url, contentType) {
  if (!/^https?:\/\//i.test(url || "")) return null;
  let parsed;
  try { parsed = new URL(url); } catch { return null; }
  if (parsed.hostname === "googlevideo.com" || parsed.hostname.endsWith(".googlevideo.com")) return null;

  const mime = (contentType || "").split(";")[0].trim().toLowerCase();
  if (HLS_EXT_RE.test(url) || mime === "application/vnd.apple.mpegurl" || mime === "application/x-mpegurl" || mime === "audio/mpegurl" || mime === "application/x-mpeg-url") {
    return { kind: "hls", mimeType: mime || "application/vnd.apple.mpegurl" };
  }
  if (/\.mpd(?:$|[?#])/i.test(url) || mime === "application/dash+xml") {
    return { kind: "dash", mimeType: mime || "application/dash+xml" };
  }
  if (SEGMENT_NOISE_RE.test(url)) return null;
  if (mime.startsWith("audio/") || AUDIO_EXT_RE.test(url)) {
    return { kind: "audio", mimeType: mime || "audio/mp4" };
  }
  if (VIDEO_EXT_RE.test(url) || mime.startsWith("video/") || mime === "application/ogg" || mime === "application/mxf") {
    return { kind: "video", mimeType: mime || "video/mp4" };
  }
  return null;
}

function recordMedia(tabId, url, info, contentLength, contentRange) {
  if (!Number.isInteger(tabId) || tabId < 0 || !info) return;
  url = normalizeMediaUrl(url);
  if (info.kind === "video" || info.kind === "audio") {
    const minBytes = info.kind === "audio" ? 8000 : 100000;
    if (contentRange) {
      const m = /\/(\d+)$/.exec(contentRange);
      if (m && Number(m[1]) > 0 && Number(m[1]) < minBytes) return;
    } else if (contentLength > 0 && contentLength < minBytes) {
      return;
    }
    const existing = tabMedia.get(tabId) || [];
    const hasManifest = existing.some(e => e.kind === "hls" || e.kind === "dash");
    if (hasManifest && /(?:\d+|seg|chunk|frag)[_-]?\d*\.(ts|aac)(?:$|[?#])/i.test(url)) return;
  }

  let list = tabMedia.get(tabId);
  if (!list) {
    list = [];
    tabMedia.set(tabId, list);
  }
  const idx = list.findIndex(item => item.url === url);
  const existingItem = idx >= 0 ? list[idx] : null;
  const referer = requestReferers.get(url) || existingItem?.referer || "";
  const preferKind = info.kind === "audio" || existingItem?.kind === "audio" ? "audio" : info.kind;
  const preferMime = info.mimeType && (info.mimeType.startsWith("audio/") || !existingItem?.mimeType?.startsWith("audio/"))
    ? info.mimeType
    : existingItem?.mimeType || info.mimeType;
  const entry = {
    url,
    kind: preferKind,
    mimeType: preferMime,
    referer,
    ts: Date.now()
  };
  if (idx >= 0) list.splice(idx, 1);
  list.unshift(entry);
  if (list.length > 30) list.length = 30;
}

function getSniffed(tabId) {
  if (!Number.isInteger(tabId) || tabId < 0) return [];
  return (tabMedia.get(tabId) || []).map(item => ({
    url: item.url,
    kind: item.kind,
    mimeType: item.mimeType,
    referer: item.referer,
    ts: item.ts
  }));
}

function sendNativeRpc(payload, timeoutMs) {
  return new Promise(resolve => {
    let settled = false;
    let port;
    const finish = result => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      try { port?.disconnect(); } catch { }
      resolve(result);
    };
    const timer = setTimeout(() => finish({ accepted: false, ok: false, error: "Flux did not respond in time." }), timeoutMs);
    try {
      port = chrome.runtime.connectNative(NATIVE_HOST);
      port.onMessage.addListener(msg => finish(msg || { accepted: false, ok: false }));
      port.onDisconnect.addListener(() => finish({ accepted: false, ok: false }));
      port.postMessage(payload);
    } catch {
      finish({ accepted: false, ok: false });
    }
  });
}

const SELECTION_MENU_ID = "flux-download-selection";
const LINK_MENU_ID = "flux-download-link";

chrome.runtime.onInstalled.addListener(() => {
  chrome.contextMenus.create({
    id: SELECTION_MENU_ID, title: "Download All Links with Flux", contexts: ["selection"]
  });
  chrome.contextMenus.create({
    id: LINK_MENU_ID,
    title: "Download with Flux",
    contexts: ["link"],
    targetUrlPatterns: ["http://*/*", "https://*/*"]
  });
});

async function downloadSelection(info, tab) {
  let candidates;
  try {
    candidates = await chrome.tabs.sendMessage(tab.id, { action: "fluxSelectedLinks" }, { frameId: info.frameId ?? 0 });
  } catch { /* Restricted pages may expose selected plain text only. */ }
  if (!candidates?.length) candidates = info.selectionText?.match(/https?:\/\/[^\s"'<>]+/gi) || [];
  const links = new Set();
  for (const value of candidates) {
    try {
      const u = new URL(value);
      if (!["http:", "https:"].includes(u.protocol) || u.username || u.password) continue;
      u.hash = "";
      if (u.href.length <= 8192) links.add(u.href);
    } catch { /* Ignore malformed URLs. */ }
  }
  const source = info.frameUrl || info.pageUrl;
  const referrer = /^https?:\/\//i.test(source || "") ? source.split("#")[0] : null;
  // Bound each message below the bridge limit, including escaped query strings.
  let batch = [], size = 0;
  for (const url of links) {
    if (batch.length === 500 || size + url.length > 64000) {
      await sendNativeRpc({ action: "openBatch", links: batch, referrer }, 30000);
      batch = []; size = 0;
    }
    batch.push(url);
    size += url.length;
  }
  if (batch.length) await sendNativeRpc({ action: "openBatch", links: batch, referrer }, 30000);
}

chrome.contextMenus.onClicked.addListener((info, tab) => {
  if (info.menuItemId === SELECTION_MENU_ID) return downloadSelection(info, tab);
  if (info.menuItemId !== LINK_MENU_ID || !/^https?:\/\//i.test(info.linkUrl || "")) return;
  const source = info.frameUrl || info.pageUrl;
  // Explicit handoffs use the existing dialog path even for links without a file extension.
  void sendNativeRpc({
    action: "openMedia",
    url: info.linkUrl,
    referrer: /^https?:\/\//i.test(source || "") ? source.split("#")[0] : null
  }, 120000);
});

// Pause the browser's download while the user decides whether Flux should take it over.
chrome.downloads.onCreated.addListener(item => {
  const url = item.finalUrl || item.url;
  if (item.incognito || item.byExtensionId || !/^https?:\/\//i.test(url || "")) return;

  (async () => {
    try { await chrome.downloads.pause(item.id); }
    catch { return; } // Already finished, cancelled, or not resumable: leave the browser alone.

    let settled = false;
    let port;
    const finish = async accepted => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      try {
        if (accepted) await chrome.downloads.cancel(item.id);
        else await chrome.downloads.resume(item.id);
      } catch { /* The user may have cancelled it in the browser in the meantime. */ }
      try { port?.disconnect(); } catch { }
    };
    const timer = setTimeout(() => finish(false), 120000);
    try {
      port = chrome.runtime.connectNative(NATIVE_HOST);
      port.onMessage.addListener(message => finish(message?.accepted === true));
      port.onDisconnect.addListener(() => finish(false));
      port.postMessage({ url, filename: item.filename || "" });
    } catch { finish(false); }
  })();
});

if (chrome.webRequest?.onBeforeRequest) {
  chrome.webRequest.onBeforeRequest.addListener(details => {
    if (details.tabId < 0) return;
    if (details.type === "main_frame") {
      tabMedia.delete(details.tabId);
      return;
    }
    const info = classifyUrl(details.url, "");
    if (info && (info.kind === "hls" || info.kind === "dash" || VIDEO_EXT_RE.test(details.url) || AUDIO_EXT_RE.test(details.url))) {
      recordMedia(details.tabId, details.url, info, 0, null);
    }
  }, { urls: ["http://*/*", "https://*/*"], types: ["main_frame", "xmlhttprequest", "media", "other"] });
}

if (chrome.webRequest?.onBeforeSendHeaders) {
  chrome.webRequest.onBeforeSendHeaders.addListener(details => {
    if (details.tabId < 0 || !Array.isArray(details.requestHeaders)) return;
    const ref = details.requestHeaders.find(h => h.name && h.name.toLowerCase() === "referer")?.value;
    if (ref) {
      requestReferers.set(normalizeMediaUrl(details.url), ref);
      if (requestReferers.size > 300) {
        const oldest = requestReferers.keys().next().value;
        requestReferers.delete(oldest);
      }
    }
  }, { urls: ["http://*/*", "https://*/*"], types: ["xmlhttprequest", "media", "other"] }, ["requestHeaders"]);
}

if (chrome.webRequest?.onHeadersReceived) {
  chrome.webRequest.onHeadersReceived.addListener(details => {
    if (details.tabId < 0 || details.statusCode < 200 || details.statusCode >= 400 || !Array.isArray(details.responseHeaders)) return;
    let contentType = "";
    let contentLength = 0;
    let contentRange = null;
    for (const h of details.responseHeaders) {
      const name = (h.name || "").toLowerCase();
      if (name === "content-type") contentType = h.value || "";
      else if (name === "content-length") contentLength = Number(h.value || 0);
      else if (name === "content-range") contentRange = h.value || null;
    }
    const info = classifyUrl(details.url, contentType);
    if (info) recordMedia(details.tabId, details.url, info, contentLength, contentRange);
  }, { urls: ["http://*/*", "https://*/*"], types: ["xmlhttprequest", "media", "other"] }, ["responseHeaders"]);
}

if (chrome.tabs?.onRemoved) {
  chrome.tabs.onRemoved.addListener(tabId => { tabMedia.delete(tabId); });
}

if (chrome.runtime?.onMessage) {
  chrome.runtime.onMessage.addListener((message, sender, sendResponse) => {
    if (!message || typeof message.type !== "string") return false;
    const tabId = sender?.tab?.id ?? -1;

    if (message.type === "flux-get-sniffed") {
      sendResponse({ streams: getSniffed(tabId) });
      return false;
    }

    if (message.type === "flux-probe-media") {
      (async () => {
        const sniffed = getSniffed(tabId);
        const sinceTs = Number.isFinite(message.sinceTs) ? message.sinceTs : 0;
        const recentSniffed = sinceTs > 0 ? sniffed.filter(s => s.ts >= sinceTs) : sniffed;
        const activeSniffed = recentSniffed.length > 0 ? recentSniffed : sniffed;
        const merged = [];
        const seen = new Set();
        const addCand = item => {
          const cleanUrl = normalizeMediaUrl(item?.url);
          if (!item || !/^https?:\/\//i.test(cleanUrl || "") || seen.has(cleanUrl)) return;
          seen.add(cleanUrl);
          merged.push({
            url: cleanUrl,
            label: item.label || null,
            height: Number.isFinite(item.height) && item.height > 0 ? Math.round(item.height) : null,
            mimeType: item.mimeType || null
          });
        };
        for (const c of (message.candidates || [])) addCand(c);
        for (const s of activeSniffed) if (s.kind === "audio") addCand({ url: s.url, mimeType: s.mimeType });
        for (const s of activeSniffed) if (s.kind !== "audio") addCand({ url: s.url, mimeType: s.mimeType });

        const sniffedReferer = activeSniffed.find(s => s.referer)?.referer;
        const result = await sendNativeRpc({
          action: "probeMedia",
          url: message.url || message.pageUrl || (merged[0]?.url ?? ""),
          pageUrl: message.pageUrl || null,
          title: message.title || null,
          referrer: message.referrer || sniffedReferer || message.pageUrl || null,
          candidates: merged.slice(0, 24),
          seed: message.seed && typeof message.seed === "object" ? message.seed : null
        }, 36000);
        sendResponse(result);
      })();
      return true;
    }

    if (message.type === "flux-open-media") {
      (async () => {
        const result = await sendNativeRpc({
          action: "openMedia",
          url: message.url,
          filename: message.filename || null,
          referrer: message.referrer || null,
          mediaChoice: message.mediaChoice || null,
          mediaTitle: message.mediaTitle || null,
          choices: Array.isArray(message.choices) ? message.choices.slice(0, 24) : null
        }, 105000);
        sendResponse(result);
      })();
      return true;
    }
    return false;
  });
}
