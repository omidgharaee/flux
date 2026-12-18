(() => {
  if (window.__fluxDmContentLoaded || !document.documentElement) {
    return;
  }
  window.__fluxDmContentLoaded = true;

  // Read the actual anchors from the frame where the user made the selection.
  chrome.runtime.onMessage?.addListener((message, sender, reply) => {
    if (message?.action !== "fluxSelectedLinks") return;
    const selection = window.getSelection();
    const links = new Set();
    if (selection && !selection.isCollapsed) {
      for (let i = 0; i < selection.rangeCount; i++) {
        const range = selection.getRangeAt(i);
        const root = range.commonAncestorContainer;
        const element = root.nodeType === 1 ? root : root.parentElement;
        const parent = element?.closest("a[href]");
        if (parent) links.add(parent.href);
        for (const a of element?.querySelectorAll("a[href]") || []) {
          if (range.intersectsNode(a)) links.add(a.href);
        }
        // A visible URL used as an anchor label can differ from its destination.
        const copy = range.cloneContents();
        for (const a of copy.querySelectorAll("a")) a.remove();
        if (!parent) {
          const nodes = document.createTreeWalker(copy, NodeFilter.SHOW_TEXT);
          while (nodes.nextNode()) {
            for (const url of nodes.currentNode.data.match(/https?:\/\/[^\s"'<>]+/gi) || []) links.add(url);
          }
        }
      }
    }
    reply([...links]);
  });

  const VIDEO_EXTENSIONS = new Set([
    "mp4", "m4v", "mkv", "webm", "mov", "avi", "flv", "f4v",
    "wmv", "asf", "3gp", "3g2", "ogv", "ogg", "mpg", "mpeg",
    "m2v", "ts", "mts", "m2ts", "vob", "rm", "rmvb", "divx",
    "mxf", "m3u8", "mpd"
  ]);

  const MIN_VIDEO_WIDTH = 180;
  const MIN_VIDEO_HEIGHT = 100;
  const MIN_UNCONTROLLED_WIDTH = 260;
  const MIN_UNCONTROLLED_HEIGHT = 150;
  const MENU_WIDTH = 286;
  const PREVIEW_CLASS_RE =
    /(?:^|[\s_-])(hover[-_]?preview|video[-_]?preview|thumb(?:nail)?[-_]?preview|moving[-_]?thumb(?:nail)?|inline[-_]?preview|preview[-_]?video|preview[-_]?player|preview[-_]?container|bg[-_]?video|background[-_]?video|hero[-_]?video|ambient[-_]?video)(?:$|[\s_-])/i;
  const PREVIEW_URL_RE =
    /encrypted-vtbn\d*\.gstatic\.com|(?:^|[/?&._-])(thumb(?:nail)?|preview)(?:[-_.]?(?:video|clip|loop|hover))?\.(?:mp4|webm|m4v|m3u8)(?:$|[?#])/i;

  const trackedVideos = new Map(); // HTMLVideoElement -> { id, button }
  const probeCache = new Map(); // cacheKey -> probeResult
  let nextVideoId = 1;
  let activeMenu = null; // { video, anchorButton, cacheKey, loading, result, error, refreshPending }
  let lastHref = location.href;
  let lastNavigationTs = Date.now();
  let rafScheduled = false;

  const host = document.createElement("div");
  host.id = "flux-dm-video-overlay";
  host.style.cssText =
    "position:fixed;inset:0;pointer-events:none;z-index:2147483647;margin:0;padding:0;border:0;";

  const shadow = host.attachShadow({ mode: "open" });
  const style = document.createElement("style");
  style.textContent = `
    :host {
      all: initial;
      font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", Roboto, Inter, sans-serif;
    }
    .flux-root {
      position: fixed;
      inset: 0;
      pointer-events: none;
      z-index: 2147483647;
    }
    .flux-root.flux-hidden {
      display: none !important;
    }
    .flux-pill {
      position: fixed;
      pointer-events: auto;
      display: inline-flex;
      align-items: center;
      gap: 6px;
      height: 30px;
      padding: 0 11px 0 7px;
      border-radius: 999px;
      border: 1px solid rgba(255, 255, 255, 0.18);
      background: rgba(15, 23, 42, 0.84);
      backdrop-filter: blur(10px);
      -webkit-backdrop-filter: blur(10px);
      color: #f8fafc;
      font-size: 12px;
      font-weight: 600;
      letter-spacing: 0.01em;
      line-height: 1;
      cursor: pointer;
      box-shadow: 0 6px 18px rgba(0, 0, 0, 0.35);
      transition: transform 0.14s ease, background 0.14s ease, border-color 0.14s ease, opacity 0.14s ease;
      user-select: none;
      opacity: 0.92;
    }
    .flux-pill:hover,
    .flux-pill.flux-active {
      background: linear-gradient(135deg, #4f46e5, #6366f1);
      border-color: rgba(199, 210, 254, 0.55);
      opacity: 1;
      transform: translateY(-1px);
    }
    .flux-pill svg {
      width: 14px;
      height: 14px;
      flex: 0 0 auto;
    }
    .flux-pill svg.flux-app-icon {
      width: 18px;
      height: 18px;
      border-radius: 5px;
    }
    .flux-menu {
      position: fixed;
      pointer-events: auto;
      width: ${MENU_WIDTH}px;
      background: rgba(15, 23, 42, 0.96);
      backdrop-filter: blur(14px);
      -webkit-backdrop-filter: blur(14px);
      border: 1px solid rgba(148, 163, 184, 0.25);
      border-radius: 12px;
      color: #f1f5f9;
      box-shadow: 0 18px 44px rgba(0, 0, 0, 0.52);
      overflow: hidden;
      font-size: 13px;
    }
    .flux-menu-header {
      display: flex;
      align-items: center;
      gap: 8px;
      padding: 10px 10px 9px 12px;
      border-bottom: 1px solid rgba(148, 163, 184, 0.16);
      background: rgba(30, 41, 59, 0.55);
    }
    .flux-menu-brand {
      width: 16px;
      height: 16px;
      flex: 0 0 auto;
    }
    .flux-menu-title {
      flex: 1 1 auto;
      min-width: 0;
      font-size: 12px;
      font-weight: 600;
      color: #e2e8f0;
      white-space: nowrap;
      overflow: hidden;
      text-overflow: ellipsis;
    }
    .flux-icon-btn {
      width: 24px;
      height: 24px;
      border: 0;
      border-radius: 6px;
      background: transparent;
      color: #94a3b8;
      cursor: pointer;
      display: inline-flex;
      align-items: center;
      justify-content: center;
      font-size: 13px;
      padding: 0;
      flex: 0 0 auto;
    }
    .flux-icon-btn:hover {
      background: rgba(148, 163, 184, 0.18);
      color: #f8fafc;
    }
    .flux-menu-body {
      max-height: 310px;
      overflow-y: auto;
      padding: 6px;
    }
    .flux-menu-body::-webkit-scrollbar {
      width: 6px;
    }
    .flux-menu-body::-webkit-scrollbar-thumb {
      background: rgba(148, 163, 184, 0.3);
      border-radius: 999px;
    }
    .flux-state {
      padding: 16px 12px;
      text-align: center;
      color: #cbd5e1;
      font-size: 12.5px;
      line-height: 1.45;
    }
    .flux-spinner {
      width: 20px;
      height: 20px;
      margin: 0 auto 8px;
      border: 2px solid rgba(148, 163, 184, 0.25);
      border-top-color: #818cf8;
      border-radius: 50%;
      animation: flux-spin 0.75s linear infinite;
    }
    @keyframes flux-spin {
      to { transform: rotate(360deg); }
    }
    .flux-choice {
      width: 100%;
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: 8px;
      padding: 8px 10px;
      border: 0;
      border-radius: 8px;
      background: transparent;
      color: #f8fafc;
      text-align: left;
      cursor: pointer;
      font-size: 12.5px;
      transition: background 0.12s ease;
    }
    .flux-choice:hover:not(:disabled) {
      background: rgba(99, 102, 241, 0.22);
    }
    .flux-choice:disabled {
      opacity: 0.65;
      cursor: wait;
    }
    .flux-choice.flux-choice-mp3 {
      margin-top: 4px;
      border-top: 1px solid rgba(148, 163, 184, 0.14);
      padding-top: 9px;
    }
    .flux-choice-left {
      display: flex;
      align-items: center;
      gap: 7px;
      min-width: 0;
      flex: 1 1 auto;
    }
    .flux-choice-label {
      font-weight: 500;
      white-space: nowrap;
      overflow: hidden;
      text-overflow: ellipsis;
    }
    .flux-badge {
      font-size: 10px;
      font-weight: 700;
      letter-spacing: 0.03em;
      padding: 2px 5px;
      border-radius: 4px;
      background: rgba(99, 102, 241, 0.28);
      color: #c7d2fe;
      flex: 0 0 auto;
    }
    .flux-badge.flux-badge-mp3 {
      background: rgba(16, 185, 129, 0.22);
      color: #6ee7b7;
    }
    .flux-choice-size {
      font-size: 11.5px;
      color: #94a3b8;
      white-space: nowrap;
      flex: 0 0 auto;
    }
    .flux-error {
      color: #fca5a5;
      margin-bottom: 10px;
      word-break: break-word;
    }
    .flux-actions {
      display: flex;
      flex-wrap: wrap;
      gap: 6px;
      justify-content: center;
    }
    .flux-btn {
      padding: 6px 10px;
      border-radius: 7px;
      border: 1px solid rgba(148, 163, 184, 0.28);
      background: rgba(30, 41, 59, 0.85);
      color: #e2e8f0;
      font-size: 12px;
      font-weight: 500;
      cursor: pointer;
    }
    .flux-btn:hover {
      background: rgba(79, 70, 229, 0.45);
      border-color: rgba(165, 180, 252, 0.5);
    }
  `;

  const root = document.createElement("div");
  root.className = "flux-root";
  shadow.appendChild(style);
  shadow.appendChild(root);

  function mountHost() {
    if (!host.isConnected && document.documentElement) {
      document.documentElement.appendChild(host);
    }
  }

  function isYouTubeHost(hostname = location.hostname) {
    const h = hostname.toLowerCase();
    return (
      h === "youtube.com" ||
      h.endsWith(".youtube.com") ||
      h === "youtube-nocookie.com" ||
      h.endsWith(".youtube-nocookie.com")
    );
  }

  function normalizeYouTubeUrl(href = location.href) {
    try {
      const parsed = new URL(href);
      if (isYouTubeHost(parsed.hostname) && parsed.pathname.startsWith("/embed/")) {
        const videoId = parsed.pathname.split("/")[2];
        if (videoId) {
          return `https://www.youtube.com/watch?v=${encodeURIComponent(videoId)}`;
        }
      }
    } catch {}
    return href;
  }

  function isFullscreenActive() {
    return Boolean(document.fullscreenElement || document.webkitFullscreenElement);
  }

  function resolveHttpUrl(raw, baseHref = location.href) {
    if (!raw || typeof raw !== "string") {
      return null;
    }
    const trimmed = raw.trim();
    if (
      !trimmed ||
      trimmed.startsWith("blob:") ||
      trimmed.startsWith("data:") ||
      trimmed.startsWith("mediastream:") ||
      trimmed.startsWith("javascript:")
    ) {
      return null;
    }
    try {
      const parsed = new URL(trimmed, baseHref);
      if (parsed.protocol === "http:" || parsed.protocol === "https:") {
        return parsed.toString();
      }
    } catch {}
    return null;
  }

  function getUrlExtension(rawUrl) {
    try {
      const parsed = new URL(rawUrl);
      const pathname = parsed.pathname.toLowerCase();
      const dot = pathname.lastIndexOf(".");
      if (dot >= 0 && dot < pathname.length - 1) {
        const ext = pathname.slice(dot + 1);
        if (/^[a-z0-9]{2,6}$/.test(ext)) {
          return ext;
        }
      }
    } catch {}
    return null;
  }

  function extensionFromMime(mimeType) {
    if (!mimeType || typeof mimeType !== "string") {
      return null;
    }
    const base = mimeType.split(";")[0].trim().toLowerCase();
    switch (base) {
      case "video/mp4":
      case "video/x-m4v":
        return "mp4";
      case "video/webm":
        return "webm";
      case "video/x-matroska":
        return "mkv";
      case "video/quicktime":
        return "mov";
      case "video/x-msvideo":
        return "avi";
      case "video/x-flv":
        return "flv";
      case "video/x-ms-wmv":
        return "wmv";
      case "video/3gpp":
        return "3gp";
      case "video/ogg":
        return "ogv";
      case "video/mp2t":
        return "ts";
      case "application/vnd.apple.mpegurl":
      case "application/x-mpegurl":
        return "m3u8";
      case "application/dash+xml":
        return "mpd";
      default:
        return base.startsWith("video/") ? base.slice(6).replace(/^x-/, "") : null;
    }
  }

  function isNoiseSegmentUrl(rawUrl) {
    try {
      const parsed = new URL(rawUrl);
      const host = parsed.hostname.toLowerCase();
      if (host.endsWith("googlevideo.com")) {
        return true;
      }
      if (parsed.searchParams.has("range")) {
        return true;
      }
      const lowerPath = parsed.pathname.toLowerCase();
      if (lowerPath.endsWith(".m4s")) {
        return true;
      }
      if (/(?:^|\/)(?:seg|chunk|frag|fragment)[-_]?\d+\.[a-z0-9]{2,5}$/i.test(lowerPath)) {
        return true;
      }
    } catch {}
    return false;
  }

  function parseHeightHint(element) {
    if (!element || typeof element.getAttribute !== "function") {
      return null;
    }
    const attrs = ["data-res", "data-quality", "data-height", "size", "res", "label", "title"];
    for (const attr of attrs) {
      const val = element.getAttribute(attr);
      if (!val) {
        continue;
      }
      const match = /\b(2160|1440|1080|720|480|360|240|144)p?\b/i.exec(val);
      if (match) {
        return parseInt(match[1], 10);
      }
    }
    return null;
  }

  function normalizeCandidateUrl(rawUrl) {
    try {
      const parsed = new URL(rawUrl);
      const host = parsed.hostname.toLowerCase();
      if (host !== "googlevideo.com" && !host.endsWith(".googlevideo.com")) {
        if (parsed.searchParams.has("bytestart") || parsed.searchParams.has("byteend")) {
          parsed.searchParams.delete("bytestart");
          parsed.searchParams.delete("byteend");
          return parsed.href;
        }
      }
    } catch {}
    return rawUrl;
  }

  function buildCandidate(url, label, height, fileExtension, mimeType) {
    return {
      url,
      label: label || null,
      height: Number.isFinite(height) && height > 0 ? height : null,
      fileExtension: fileExtension || getUrlExtension(url) || null,
      mimeType: mimeType || null
    };
  }

  function addCandidate(map, url, label, height, fileExtension, mimeType) {
    url = normalizeCandidateUrl(url);
    if (!url || isNoiseSegmentUrl(url)) {
      return;
    }
    const existing = map.get(url);
    const ext = fileExtension || getUrlExtension(url) || null;
    if (!existing) {
      map.set(url, buildCandidate(url, label, height, ext, mimeType));
      return;
    }
    if (!existing.label && label) {
      existing.label = label;
    }
    if (!existing.height && Number.isFinite(height) && height > 0) {
      existing.height = height;
    }
    if (!existing.fileExtension && ext) {
      existing.fileExtension = ext;
    }
    if (!existing.mimeType && mimeType) {
      existing.mimeType = mimeType;
    }
  }

  function isInstagramHost() {
    const h = location.hostname.toLowerCase();
    return h === "instagram.com" || h.endsWith(".instagram.com");
  }

  function unescapeJsonString(raw) {
    try {
      return JSON.parse(`"${raw}"`);
    } catch {
      return null;
    }
  }

  function collectInstagramCandidates(map) {
    const codeMatch = /\/(?:reel|reels|p|tv)\/([A-Za-z0-9_-]+)/i.exec(location.pathname || "");
    const activeCode = codeMatch ? codeMatch[1] : null;
    const scripts = document.querySelectorAll('script[type="application/json"]');
    for (const script of scripts) {
      const text = script.textContent || "";
      if (!text || (!text.includes("video_versions") && !text.includes("video_dash_manifest"))) {
        continue;
      }
      if (activeCode && !text.includes(activeCode)) {
        continue;
      }

      const dashRe = /"video_dash_manifest"\s*:\s*"((?:\\.|[^"\\])+)"/g;
      let dashMatch;
      while ((dashMatch = dashRe.exec(text)) !== null) {
        const xml = unescapeJsonString(dashMatch[1]);
        if (!xml || !xml.includes("<MPD")) {
          continue;
        }
        const setRe = /<AdaptationSet([^>]*)>([\s\S]*?)<\/AdaptationSet>/gi;
        let setMatch;
        while ((setMatch = setRe.exec(xml)) !== null) {
          const setAttrs = setMatch[1] || "";
          const setBody = setMatch[2] || "";
          const setMime = /\bmimeType=["']([^"']+)["']/i.exec(setAttrs)?.[1]?.toLowerCase() || "";
          const setType = /\bcontentType=["']([^"']+)["']/i.exec(setAttrs)?.[1]?.toLowerCase() || "";
          const repRe = /<Representation([^>]*)>([\s\S]*?)<\/Representation>/gi;
          let repMatch;
          while ((repMatch = repRe.exec(setBody)) !== null) {
            const repAttrs = repMatch[1] || "";
            const repBody = repMatch[2] || "";
            const baseMatch = /<BaseURL[^>]*>([^<]+)<\/BaseURL>/i.exec(repBody);
            const rawUrl = baseMatch?.[1]?.replace(/&amp;/g, "&").trim();
            const resolved = resolveHttpUrl(rawUrl);
            if (!resolved) {
              continue;
            }
            const repMime = /\bmimeType=["']([^"']+)["']/i.exec(repAttrs)?.[1]?.toLowerCase() || setMime;
            const isAudio = repMime.startsWith("audio/") || setType === "audio";
            const hVal = parseInt(/\bheight=["'](\d+)["']/i.exec(repAttrs)?.[1] || "", 10);
            const height = !isAudio && Number.isFinite(hVal) && hVal > 0 ? hVal : null;
            addCandidate(map, resolved, height ? `${height}p` : null, height, isAudio ? "m4a" : "mp4", isAudio ? "audio/mp4" : "video/mp4");
          }
        }
      }

      const versRe = /"video_versions"\s*:\s*(\[[^\]]*(?:\[[^\]]*\][^\]]*)*\])/g;
      let versMatch;
      while ((versMatch = versRe.exec(text)) !== null) {
        try {
          const arr = JSON.parse(versMatch[1]);
          if (!Array.isArray(arr)) {
            continue;
          }
          for (const item of arr) {
            const resolved = resolveHttpUrl(item?.url);
            if (!resolved) {
              continue;
            }
            const hVal = Number(item?.height);
            const height = Number.isFinite(hVal) && hVal > 0 ? hVal : null;
            addCandidate(map, resolved, height ? `${height}p` : null, height, "mp4", "video/mp4");
          }
        } catch {}
      }
    }
  }

  function collectVideoCandidates(video) {
    const map = new Map();

    if (video) {
      const sources = video.querySelectorAll("source");
      for (const source of sources) {
        const src = resolveHttpUrl(source.getAttribute("src") || source.src);
        if (!src) {
          continue;
        }
        const mime = source.getAttribute("type") || "";
        const height = parseHeightHint(source);
        const label =
          source.getAttribute("label") ||
          source.getAttribute("data-quality") ||
          source.getAttribute("data-res") ||
          (height ? `${height}p` : null);
        const ext = getUrlExtension(src) || extensionFromMime(mime);
        addCandidate(map, src, label, height, ext);
      }

      const directAttrs = [
        video.currentSrc,
        video.getAttribute("src"),
        video.src,
        video.getAttribute("data-src"),
        video.getAttribute("data-video-src")
      ];
      for (const raw of directAttrs) {
        const resolved = resolveHttpUrl(raw);
        if (resolved) {
          const height = parseHeightHint(video);
          addCandidate(map, resolved, height ? `${height}p` : null, height, null);
        }
      }
    }

    if (!isYouTubeHost()) {
      if (isInstagramHost()) {
        collectInstagramCandidates(map);
      }
      const metaSelectors = [
        'meta[property="og:video:secure_url"]',
        'meta[property="og:video:url"]',
        'meta[property="og:video"]',
        'meta[name="twitter:player:stream"]'
      ];
      for (const selector of metaSelectors) {
        const meta = document.querySelector(selector);
        const raw = meta?.getAttribute("content");
        const resolved = resolveHttpUrl(raw);
        if (!resolved) {
          continue;
        }
        const ext = getUrlExtension(resolved);
        if (ext && VIDEO_EXTENSIONS.has(ext)) {
          addCandidate(map, resolved, null, null, ext);
        }
      }

      try {
        const entries = performance.getEntriesByType("resource");
        for (let i = entries.length - 1; i >= 0; i--) {
          const entry = entries[i];
          const resolved = resolveHttpUrl(entry?.name);
          if (!resolved) {
            continue;
          }
          const ext = getUrlExtension(resolved);
          if (ext && VIDEO_EXTENSIONS.has(ext)) {
            addCandidate(map, resolved, null, null, ext);
          } else if (entry.initiatorType === "video") {
            addCandidate(map, resolved, null, null, null);
          }
        }
      } catch {}
    }

    const candidates = Array.from(map.values());
    // Prefer manifest formats (.m3u8 / .mpd) first
    candidates.sort((a, b) => {
      const aManifest = a.fileExtension === "m3u8" || a.fileExtension === "mpd" ? 1 : 0;
      const bManifest = b.fileExtension === "m3u8" || b.fileExtension === "mpd" ? 1 : 0;
      if (aManifest !== bManifest) {
        return bManifest - aManifest;
      }
      return (b.height || 0) - (a.height || 0);
    });
    return candidates;
  }

  function getVideoTitle(video) {
    if (isYouTubeHost()) {
      const ytSelectors = [
        "ytd-watch-metadata #title h1 yt-formatted-string",
        "ytd-watch-metadata #title h1",
        "#above-the-fold #title h1 yt-formatted-string",
        "#above-the-fold #title h1",
        "ytd-reel-player-header-renderer h2",
        ".ytp-title-link"
      ];
      for (const sel of ytSelectors) {
        const text = document.querySelector(sel)?.textContent?.trim();
        if (text) {
          return text;
        }
      }
      if (document.title) {
        const cleaned = document.title.replace(/\s*-\s*YouTube$/i, "").trim();
        if (cleaned) {
          return cleaned;
        }
      }
    }

    if (video) {
      const directTitle = (video.getAttribute("title") || video.getAttribute("aria-label") || "").trim();
      if (directTitle) {
        return directTitle;
      }
    }

    const ogTitle = document.querySelector('meta[property="og:title"]')?.getAttribute("content")?.trim();
    if (ogTitle) {
      return ogTitle;
    }

    const h1 = document.querySelector("h1")?.textContent?.trim();
    if (h1 && h1.length <= 140) {
      return h1;
    }

    return (document.title || "video").trim();
  }

  function getProbeTarget(video) {
    if (isYouTubeHost()) {
      return normalizeYouTubeUrl(location.href);
    }
    const candidates = collectVideoCandidates(video);
    return candidates.length > 0 ? candidates[0].url : location.href;
  }

  function isSearchResultsPage() {
    const h = (location.hostname || "").toLowerCase();
    const p = (location.pathname || "").toLowerCase();
    if ((h === "google.com" || /(?:^|\.)google\.[a-z.]+$/.test(h)) && (p === "/search" || p.startsWith("/search/"))) {
      return true;
    }
    if ((h === "bing.com" || h.endsWith(".bing.com")) && (p === "/search" || p.startsWith("/videos/search"))) {
      return true;
    }
    if ((h === "yandex.com" || h === "yandex.ru" || h.endsWith(".yandex.com") || h.endsWith(".yandex.ru")) && p.startsWith("/search")) {
      return true;
    }
    return false;
  }

  function hasNativeControls(video) {
    return Boolean(video.controls || (typeof video.getAttribute === "function" && video.getAttribute("controls") !== null));
  }

  function isMutedVideo(video) {
    return Boolean(
      video.muted ||
      video.defaultMuted ||
      (typeof video.getAttribute === "function" && video.getAttribute("muted") !== null)
    );
  }

  function isLoopingVideo(video) {
    return Boolean(
      video.loop ||
      (typeof video.getAttribute === "function" && video.getAttribute("loop") !== null)
    );
  }

  function isAutoplayVideo(video) {
    return Boolean(
      video.autoplay ||
      (typeof video.getAttribute === "function" && video.getAttribute("autoplay") !== null)
    );
  }

  function isPreviewVideo(video, rect) {
    const controls = hasNativeControls(video);

    if (isSearchResultsPage() && !controls) {
      return true;
    }

    if (isYouTubeHost() && !extractYouTubeVideoId(location.href)) {
      return true;
    }

    const srcUrl =
      video.currentSrc ||
      video.src ||
      (typeof video.getAttribute === "function" ? video.getAttribute("src") : "") ||
      "";
    if (!controls && srcUrl && PREVIEW_URL_RE.test(srcUrl)) {
      return true;
    }

    let node = video;
    for (let depth = 0; node && depth < 10; depth++) {
      const tag = (node.tagName || "").toUpperCase();
      if (tag === "HTML" || tag === "BODY" || tag === "#SHADOW") {
        break;
      }
      if (
        tag === "YTD-VIDEO-PREVIEW" ||
        tag === "YTD-MOVING-THUMBNAIL-RENDERER" ||
        tag === "YTD-THUMBNAIL-OVERLAY-MOVING-THUMBNAIL-RENDERER" ||
        tag === "YTD-MINIPLAYER"
      ) {
        return true;
      }
      if (!controls) {
        if (tag === "A" && typeof node.getAttribute === "function" && node.getAttribute("href")) {
          return true;
        }
        if (typeof node.getAttribute === "function" && node.getAttribute("role") === "link") {
          return true;
        }
        const id = node.id || (typeof node.getAttribute === "function" ? node.getAttribute("id") : "") || "";
        const cls =
          typeof node.className === "string"
            ? node.className
            : (typeof node.getAttribute === "function" ? node.getAttribute("class") : "") || "";
        if (id === "inline-preview-player" || cls.includes("ytp-inline-preview-mode")) {
          return true;
        }
        if (depth <= 4 && (PREVIEW_CLASS_RE.test(id) || PREVIEW_CLASS_RE.test(cls))) {
          return true;
        }
      }
      node = node.parentElement || node.parentNode;
    }

    if (!controls) {
      if (rect.width < MIN_UNCONTROLLED_WIDTH || rect.height < MIN_UNCONTROLLED_HEIGHT) {
        return true;
      }
      const muted = isMutedVideo(video);
      const compact = rect.width < 460 && rect.height < 300;
      const duration = Number(video.duration);
      if (muted && compact && Number.isFinite(duration) && duration > 0 && duration <= 12) {
        return true;
      }
      if (muted && compact && isLoopingVideo(video) && isAutoplayVideo(video)) {
        return true;
      }
    }

    return false;
  }

  function isVideoVisible(video) {
    if (!video || !video.isConnected) {
      return false;
    }
    const rect = video.getBoundingClientRect();
    if (rect.width < MIN_VIDEO_WIDTH || rect.height < MIN_VIDEO_HEIGHT) {
      return false;
    }
    if (
      rect.bottom <= 0 ||
      rect.right <= 0 ||
      rect.top >= window.innerHeight ||
      rect.left >= window.innerWidth
    ) {
      return false;
    }
    const styleInfo = window.getComputedStyle(video);
    if (
      styleInfo.display === "none" ||
      styleInfo.visibility === "hidden" ||
      parseFloat(styleInfo.opacity || "1") <= 0.05
    ) {
      return false;
    }
    if (isPreviewVideo(video, rect)) {
      return false;
    }
    return true;
  }

  function stopEvents(el) {
    const events = ["pointerdown", "mousedown", "mouseup", "click", "dblclick"];
    for (const evt of events) {
      el.addEventListener(evt, (e) => {
        e.stopPropagation();
      });
    }
  }

  function createFluxIconSvg(className) {
    const svgNS = "http://www.w3.org/2000/svg";
    const svg = document.createElementNS(svgNS, "svg");
    svg.setAttribute("viewBox", "24 24 408 408");
    svg.setAttribute("aria-hidden", "true");
    if (className) {
      svg.setAttribute("class", className);
      svg.className = className;
    }

    const g = document.createElementNS(svgNS, "g");
    g.setAttribute("transform", "translate(-57 -57) scale(1.25)");

    const bg = document.createElementNS(svgNS, "rect");
    bg.setAttribute("x", "65");
    bg.setAttribute("y", "65");
    bg.setAttribute("width", "326");
    bg.setAttribute("height", "326");
    bg.setAttribute("rx", "82");
    bg.setAttribute("fill", "#183934");

    const border = document.createElementNS(svgNS, "rect");
    border.setAttribute("x", "69");
    border.setAttribute("y", "69");
    border.setAttribute("width", "318");
    border.setAttribute("height", "318");
    border.setAttribute("rx", "78");
    border.setAttribute("fill", "none");
    border.setAttribute("stroke", "#3D9D87");
    border.setAttribute("stroke-width", "12");

    const bolt = document.createElementNS(svgNS, "path");
    bolt.setAttribute("d", "M250 112 158 235h61l-13 75 95-125h-61z");
    bolt.setAttribute("fill", "#79EACD");

    const tray = document.createElementNS(svgNS, "path");
    tray.setAttribute("d", "M151 316v14c0 9 7 16 16 16h122c9 0 16-7 16-16v-14");
    tray.setAttribute("fill", "none");
    tray.setAttribute("stroke", "#79EACD");
    tray.setAttribute("stroke-width", "20");
    tray.setAttribute("stroke-linecap", "round");
    tray.setAttribute("stroke-linejoin", "round");

    g.appendChild(bg);
    g.appendChild(border);
    g.appendChild(bolt);
    g.appendChild(tray);
    svg.appendChild(g);
    return svg;
  }

  function createDownloadSvg() {
    const svgNS = "http://www.w3.org/2000/svg";
    const svg = document.createElementNS(svgNS, "svg");
    svg.setAttribute("viewBox", "0 0 24 24");
    svg.setAttribute("fill", "none");
    svg.setAttribute("stroke", "currentColor");
    svg.setAttribute("stroke-width", "2.3");
    svg.setAttribute("stroke-linecap", "round");
    svg.setAttribute("stroke-linejoin", "round");

    const p1 = document.createElementNS(svgNS, "path");
    p1.setAttribute("d", "M12 3v12");
    const p2 = document.createElementNS(svgNS, "path");
    p2.setAttribute("d", "m7 11 5 5 5-5");
    const p3 = document.createElementNS(svgNS, "path");
    p3.setAttribute("d", "M5 20h14");
    svg.appendChild(p1);
    svg.appendChild(p2);
    svg.appendChild(p3);
    return svg;
  }

  function createPillButton(video) {
    const btn = document.createElement("button");
    btn.type = "button";
    btn.className = "flux-pill";
    btn.title = "Download video or MP3 with Flux";
    btn.appendChild(createFluxIconSvg("flux-app-icon"));

    const text = document.createElement("span");
    text.textContent = "Download";
    btn.appendChild(text);
    btn.appendChild(createDownloadSvg());

    stopEvents(btn);
    btn.addEventListener("click", (e) => {
      e.preventDefault();
      e.stopPropagation();
      if (activeMenu && activeMenu.video === video) {
        closeMenu();
      } else {
        openMenuForVideo(video, btn);
      }
    });

    root.appendChild(btn);
    return btn;
  }

  function positionButton(btn, rect) {
    const pillWidth = btn.offsetWidth || 116;
    const pillHeight = btn.offsetHeight || 30;
    const left = Math.max(8, Math.min(window.innerWidth - pillWidth - 8, rect.right - pillWidth - 10));
    const top = Math.max(8, Math.min(window.innerHeight - pillHeight - 8, rect.top + 10));
    btn.style.left = `${Math.round(left)}px`;
    btn.style.top = `${Math.round(top)}px`;
  }

  function syncVideos() {
    rafScheduled = false;
    mountHost();

    if (location.href !== lastHref) {
      lastHref = location.href;
      lastNavigationTs = Date.now();
      closeMenu();
    }

    if (isFullscreenActive()) {
      root.classList.add("flux-hidden");
      return;
    }
    root.classList.remove("flux-hidden");

    const seen = new Set();
    const videos = document.querySelectorAll("video");
    for (const video of videos) {
      seen.add(video);
      if (!isVideoVisible(video)) {
        const existing = trackedVideos.get(video);
        if (existing) {
          existing.button.style.display = "none";
        }
        continue;
      }

      let entry = trackedVideos.get(video);
      if (!entry) {
        entry = {
          id: nextVideoId++,
          button: createPillButton(video)
        };
        trackedVideos.set(video, entry);
      }
      entry.button.style.display = "inline-flex";
      entry.button.classList.toggle("flux-active", Boolean(activeMenu && activeMenu.video === video));
      positionButton(entry.button, video.getBoundingClientRect());
    }

    for (const [video, entry] of trackedVideos.entries()) {
      if (!seen.has(video) || !video.isConnected) {
        entry.button.remove();
        trackedVideos.delete(video);
        if (activeMenu && activeMenu.video === video) {
          closeMenu();
        }
      }
    }

    if (activeMenu) {
      if (!isVideoVisible(activeMenu.video)) {
        closeMenu();
      } else {
        positionMenu();
      }
    }
  }

  function scheduleSync() {
    if (!rafScheduled) {
      rafScheduled = true;
      requestAnimationFrame(syncVideos);
    }
  }

  function formatBytes(bytes) {
    if (!Number.isFinite(bytes) || bytes <= 0) {
      return "";
    }
    if (bytes >= 1024 * 1024 * 1024) {
      return `${(bytes / (1024 * 1024 * 1024)).toFixed(2)} GB`;
    }
    if (bytes >= 1024 * 1024) {
      return `${(bytes / (1024 * 1024)).toFixed(1)} MB`;
    }
    return `${Math.max(1, Math.round(bytes / 1024))} KB`;
  }

  function sanitizeFilename(name) {
    const cleaned = (name || "video")
      .replace(/[<>:"/\\|?*\u0000-\u001f]+/g, " ")
      .replace(/\s+/g, " ")
      .trim()
      .slice(0, 120);
    return cleaned || "video";
  }

  function ensureExtension(baseName, ext) {
    const cleanExt = (ext || "mp4").replace(/^\.+/, "").toLowerCase();
    const safeBase = sanitizeFilename(baseName);
    const knownStrip = new RegExp(`\\.${cleanExt}$`, "i");
    return `${safeBase.replace(knownStrip, "")}.${cleanExt}`;
  }

  function badgeForChoice(choice) {
    const id = (choice.id || "").toLowerCase();
    if (id === "mp3" || (choice.fileExtension || "").toLowerCase() === "mp3") {
      return { text: "MP3", isMp3: true };
    }
    const label = choice.label || "";
    const resMatch = /\b(\d{3,4})p/i.exec(label);
    if (resMatch) {
      const h = parseInt(resMatch[1], 10);
      if (h >= 2160) return { text: "4K", isMp3: false };
      if (h >= 1440) return { text: "2K", isMp3: false };
      if (h >= 720) return { text: "HD", isMp3: false };
    }
    if (choice.fileExtension) {
      return { text: choice.fileExtension.toUpperCase(), isMp3: false };
    }
    return null;
  }

  function sendRuntimeMessage(payload) {
    return new Promise((resolve) => {
      try {
        chrome.runtime.sendMessage(payload, (response) => {
          if (chrome.runtime.lastError) {
            resolve({ accepted: false, ok: false, error: chrome.runtime.lastError.message });
            return;
          }
          resolve(response || { accepted: false, ok: false });
        });
      } catch (err) {
        resolve({ accepted: false, ok: false, error: String(err?.message || err) });
      }
    });
  }

  function closeMenu() {
    if (!activeMenu) {
      return;
    }
    const entry = trackedVideos.get(activeMenu.video);
    if (entry) {
      entry.button.classList.remove("flux-active");
    }
    activeMenu.menuEl.remove();
    activeMenu = null;
  }

  function positionMenu() {
    if (!activeMenu) {
      return;
    }
    const btnRect = activeMenu.anchorButton.getBoundingClientRect();
    const menuEl = activeMenu.menuEl;
    const menuHeight = menuEl.offsetHeight || 220;

    let left = btnRect.right - MENU_WIDTH;
    left = Math.max(8, Math.min(window.innerWidth - MENU_WIDTH - 8, left));

    let top = btnRect.bottom + 6;
    if (top + menuHeight > window.innerHeight - 8 && btnRect.top - menuHeight - 6 >= 8) {
      top = btnRect.top - menuHeight - 6;
    } else {
      top = Math.max(8, Math.min(window.innerHeight - menuHeight - 8, top));
    }

    menuEl.style.left = `${Math.round(left)}px`;
    menuEl.style.top = `${Math.round(top)}px`;
  }

  async function selectChoice(choice, state) {
    const title = state.result?.title || getVideoTitle(state.video);
    const ext = choice.id === "mp3" ? "mp3" : choice.fileExtension || "mp4";
    const filename = ensureExtension(title, ext);
    const targetUrl = choice.url || state.result?.mediaUrl || getProbeTarget(state.video);

    const response = await sendRuntimeMessage({
      type: "flux-open-media",
      url: targetUrl,
      filename,
      referrer: location.href,
      mediaChoice: choice.id,
      mediaTitle: title,
      choices: state.result?.choices || null
    });

    if (response?.accepted) {
      closeMenu();
      return;
    }

    state.error = response?.error || "Could not open Flux download dialog. Make sure Flux is installed and running.";
    state.loading = false;
    renderMenuBody(state);
  }

  async function triggerQuickFallback(directUrl, isMp3, state) {
    const title = getVideoTitle(state.video);
    const ext = isMp3 ? "mp3" : getUrlExtension(directUrl) || "mp4";
    const response = await sendRuntimeMessage({
      type: "flux-open-media",
      url: directUrl,
      filename: ensureExtension(title, ext),
      referrer: location.href,
      mediaChoice: isMp3 ? "mp3" : null,
      mediaTitle: title,
      choices: null
    });
    if (response?.accepted) {
      closeMenu();
    } else {
      state.error = "Could not connect to Flux desktop app.";
      renderMenuBody(state);
    }
  }

  function renderMenuBody(state) {
    const { menuEl, video } = state;
    const titleEl = menuEl.querySelector(".flux-menu-title");
    const bodyEl = menuEl.querySelector(".flux-menu-body");
    if (!titleEl || !bodyEl) {
      return;
    }

    titleEl.textContent = state.result?.title || getVideoTitle(video);
    bodyEl.textContent = "";

    if (state.loading) {
      const box = document.createElement("div");
      box.className = "flux-state";
      const spin = document.createElement("div");
      spin.className = "flux-spinner";
      const msg = document.createElement("div");
      msg.textContent = "Inspecting available qualities & MP3...";
      box.appendChild(spin);
      box.appendChild(msg);
      bodyEl.appendChild(box);
      positionMenu();
      return;
    }

    const choices = state.result?.choices;
    if (choices && choices.length > 0) {
      for (const choice of choices) {
        const row = document.createElement("button");
        row.type = "button";
        row.className = "flux-choice" + (choice.id === "mp3" ? " flux-choice-mp3" : "");

        const left = document.createElement("span");
        left.className = "flux-choice-left";

        const badgeInfo = badgeForChoice(choice);
        if (badgeInfo) {
          const badge = document.createElement("span");
          badge.className = "flux-badge" + (badgeInfo.isMp3 ? " flux-badge-mp3" : "");
          badge.textContent = badgeInfo.text;
          left.appendChild(badge);
        }

        const label = document.createElement("span");
        label.className = "flux-choice-label";
        label.textContent = choice.label || choice.id;
        left.appendChild(label);

        const sizeSpan = document.createElement("span");
        sizeSpan.className = "flux-choice-size";
        sizeSpan.textContent = formatBytes(choice.size);

        row.appendChild(left);
        row.appendChild(sizeSpan);

        row.addEventListener("click", () => {
          row.disabled = true;
          sizeSpan.textContent = "Opening...";
          void selectChoice(choice, state);
        });
        bodyEl.appendChild(row);
      }

      if (state.error) {
        const err = document.createElement("div");
        err.className = "flux-state flux-error";
        err.textContent = state.error;
        bodyEl.appendChild(err);
      }

      positionMenu();
      return;
    }

    const box = document.createElement("div");
    box.className = "flux-state";

    const err = document.createElement("div");
    err.className = "flux-error";
    err.textContent = state.error || "No downloadable video streams were found yet.";
    box.appendChild(err);

    const actions = document.createElement("div");
    actions.className = "flux-actions";

    const retryBtn = document.createElement("button");
    retryBtn.type = "button";
    retryBtn.className = "flux-btn";
    retryBtn.textContent = "Retry";
    retryBtn.addEventListener("click", () => void runProbe(state, true));
    actions.appendChild(retryBtn);

    const directCandidates = isYouTubeHost() ? [] : collectVideoCandidates(video);
    if (directCandidates.length > 0) {
      const directBtn = document.createElement("button");
      directBtn.type = "button";
      directBtn.className = "flux-btn";
      directBtn.textContent = "Download Video";
      directBtn.addEventListener("click", () => void triggerQuickFallback(directCandidates[0].url, false, state));
      actions.appendChild(directBtn);

      const mp3Btn = document.createElement("button");
      mp3Btn.type = "button";
      mp3Btn.className = "flux-btn";
      mp3Btn.textContent = "Download MP3";
      mp3Btn.addEventListener("click", () => void triggerQuickFallback(directCandidates[0].url, true, state));
      actions.appendChild(mp3Btn);
    }

    box.appendChild(actions);
    bodyEl.appendChild(box);
    positionMenu();
  }

  function extractYouTubeVideoId(rawUrl) {
    try {
      const parsed = new URL(rawUrl, location.href);
      const parts = parsed.pathname.split("/").filter(Boolean);
      const id =
        parsed.hostname.toLowerCase() === "youtu.be"
          ? parts[0]
          : parts[0] === "shorts" || parts[0] === "embed" || parts[0] === "live"
            ? parts[1]
            : parsed.searchParams.get("v");
      return id && /^[A-Za-z0-9_-]{11}$/.test(id) ? id : null;
    } catch {
      return null;
    }
  }

  function extractJsonAfter(source, marker) {
    let offset = 0;
    while ((offset = source.indexOf(marker, offset)) >= 0) {
      offset += marker.length;
      const start = source.indexOf("{", offset);
      if (start < 0 || start - offset > 60) {
        continue;
      }
      let depth = 0;
      let inString = false;
      let escape = false;
      for (let i = start; i < source.length; i++) {
        const ch = source[i];
        if (inString) {
          if (escape) {
            escape = false;
          } else if (ch === "\\") {
            escape = true;
          } else if (ch === "\"") {
            inString = false;
          }
          continue;
        }
        if (ch === "\"") {
          inString = true;
        } else if (ch === "{") {
          depth++;
        } else if (ch === "}") {
          depth--;
          if (depth === 0) {
            try {
              return JSON.parse(source.slice(start, i + 1));
            } catch {
              break;
            }
          }
        }
      }
    }
    return null;
  }

  function extractConfigString(html, name) {
    const escaped = name.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
    const match = new RegExp(`"${escaped}"\\s*:\\s*("(?:\\\\.|[^"\\\\])*")`).exec(html);
    if (!match) {
      return null;
    }
    try {
      return JSON.parse(match[1]);
    } catch {
      return null;
    }
  }

  function trimYouTubeFormats(formats) {
    if (!Array.isArray(formats)) {
      return null;
    }
    const audio = [];
    const video = [];
    for (const f of formats) {
      if (!f) {
        continue;
      }
      if (f.drmFamilies || f.licenseInfos || f.type === "FORMAT_STREAM_TYPE_OTF") {
        continue;
      }
      const cipher = f.signatureCipher || f.cipher || null;
      if (!f.url && !cipher) {
        continue;
      }
      const entry = {
        itag: Number(f.itag) || 0,
        mimeType: f.mimeType || null,
        url: f.url || null,
        signatureCipher: f.signatureCipher || null,
        cipher: f.cipher || null,
        height: Number.isFinite(f.height) ? f.height : null,
        bitrate: Number.isFinite(f.bitrate) ? f.bitrate : null,
        contentLength: f.contentLength != null ? String(f.contentLength) : null,
        lastModified: f.lastModified != null ? String(f.lastModified) : null,
        audioChannels: Number.isFinite(f.audioChannels) ? f.audioChannels : null,
        audioQuality: f.audioQuality || null
      };
      const isAudioOnly =
        typeof entry.mimeType === "string" && entry.mimeType.toLowerCase().startsWith("audio/");
      if (isAudioOnly) {
        audio.push(entry);
      } else {
        video.push(entry);
      }
    }
    // Guarantee audio formats are preserved even when a video has >64 adaptive tracks (4K/HDR/AV1/dubs).
    audio.sort((a, b) => (b.bitrate || 0) - (a.bitrate || 0));
    const keptAudio = audio.slice(0, 16);
    const keptVideo = video.slice(0, 64 - keptAudio.length);
    const trimmed = keptVideo.concat(keptAudio);
    return trimmed.length > 0 ? trimmed : null;
  }

  function seedHasStreams(player, videoId) {
    if (!player || player.playabilityStatus?.status !== "OK") {
      return false;
    }
    if (player.videoDetails?.videoId && player.videoDetails.videoId !== videoId) {
      return false;
    }
    const sd = player.streamingData;
    return Boolean(
      sd &&
        (sd.hlsManifestUrl ||
          (Array.isArray(sd.formats) && sd.formats.length > 0) ||
          (Array.isArray(sd.adaptiveFormats) && sd.adaptiveFormats.length > 0))
    );
  }

  async function collectYouTubeBrowserSeed(pageUrl) {
    if (typeof fetch !== "function" || !isYouTubeHost()) {
      return null;
    }
    const videoId = extractYouTubeVideoId(pageUrl);
    if (!videoId) {
      return null;
    }
    try {
      const origin = location.origin || "https://www.youtube.com";
      const watchResp = await fetch(
        `${origin}/watch?v=${encodeURIComponent(videoId)}&hl=en&bpctr=9999999999`,
        { credentials: "include" }
      );
      if (!watchResp.ok) {
        return null;
      }
      const html = await watchResp.text();
      let jsUrl = extractConfigString(html, "jsUrl") || extractConfigString(html, "PLAYER_JS_URL");
      if (!jsUrl) {
        const jsMatch = /<script[^>]+src=["'](\/s\/player\/[^"']+base\.js)["']/i.exec(html);
        if (jsMatch) {
          jsUrl = jsMatch[1];
        }
      }
      let player = extractJsonAfter(html, "ytInitialPlayerResponse");
      if (!seedHasStreams(player, videoId)) {
        const innertubeCtx = extractJsonAfter(html, '"INNERTUBE_CONTEXT":');
        const apiKey = extractConfigString(html, "INNERTUBE_API_KEY");
        if (innertubeCtx?.client) {
          const playerResp = await fetch(
            `${origin}/youtubei/v1/player?prettyPrint=false${apiKey ? `&key=${encodeURIComponent(apiKey)}` : ""}`,
            {
              method: "POST",
              credentials: "include",
              headers: { "Content-Type": "application/json" },
              body: JSON.stringify({
                context: innertubeCtx,
                videoId,
                contentCheckOk: true,
                racyCheckOk: true
              })
            }
          );
          if (playerResp.ok) {
            player = await playerResp.json();
          }
        }
      }
      if (!seedHasStreams(player, videoId)) {
        return null;
      }
      const sd = player.streamingData || {};
      const formats = trimYouTubeFormats(sd.formats);
      const adaptiveFormats = trimYouTubeFormats(sd.adaptiveFormats);
      if (!sd.hlsManifestUrl && !formats && !adaptiveFormats) {
        return null;
      }
      return {
        videoId,
        title: player.videoDetails?.title || null,
        status: player.playabilityStatus?.status || null,
        jsUrl: jsUrl || null,
        hlsManifestUrl: sd.hlsManifestUrl || null,
        formats,
        adaptiveFormats
      };
    } catch {
      return null;
    }
  }

  async function runProbe(state, forceRefresh) {
    const pageUrl = isYouTubeHost() ? normalizeYouTubeUrl(location.href) : location.href;
    const candidates = isYouTubeHost() ? [] : collectVideoCandidates(state.video);
    const primaryUrl = isYouTubeHost()
      ? pageUrl
      : candidates.length > 0
        ? candidates[0].url
        : pageUrl;
    const title = getVideoTitle(state.video);
    const cacheKey = `${pageUrl}::${primaryUrl}`;

    if (!forceRefresh && probeCache.has(cacheKey)) {
      state.loading = false;
      state.result = probeCache.get(cacheKey);
      state.error = null;
      renderMenuBody(state);
      return;
    }

    state.loading = true;
    state.error = null;
    renderMenuBody(state);

    let response = await sendRuntimeMessage({
      type: "flux-probe-media",
      url: primaryUrl,
      pageUrl,
      title,
      referrer: location.href,
      sinceTs: Math.max(0, lastNavigationTs - 3000),
      candidates
    });

    if (activeMenu !== state) {
      return;
    }

    if (!response?.ok && response?.accepted !== false && isYouTubeHost()) {
      const seed = await collectYouTubeBrowserSeed(pageUrl);
      if (activeMenu !== state) {
        return;
      }
      if (seed) {
        response = await sendRuntimeMessage({
          type: "flux-probe-media",
          url: primaryUrl,
          pageUrl,
          title: seed.title || title,
          referrer: location.href,
          candidates,
          seed
        });
        if (activeMenu !== state) {
          return;
        }
      }
    }

    state.loading = false;
    if (response?.ok && Array.isArray(response.choices) && response.choices.length > 0) {
      const result = {
        title: response.title || title,
        mediaUrl: response.mediaUrl || primaryUrl,
        choices: response.choices
      };
      probeCache.set(cacheKey, result);
      state.result = result;
      state.error = null;
    } else {
      state.result = null;
      state.error =
        response?.error ||
        (response?.accepted === false
          ? "Flux desktop app is not responding. Launch Flux or play the video and retry."
          : "No downloadable stream detected yet. Play the video for a moment and click Retry.");
    }
    renderMenuBody(state);
  }

  function openMenuForVideo(video, anchorButton) {
    closeMenu();

    const menuEl = document.createElement("div");
    menuEl.className = "flux-menu";
    stopEvents(menuEl);

    const header = document.createElement("div");
    header.className = "flux-menu-header";

    const dot = createFluxIconSvg("flux-menu-brand");

    const title = document.createElement("span");
    title.className = "flux-menu-title";
    title.textContent = getVideoTitle(video);

    const refreshBtn = document.createElement("button");
    refreshBtn.type = "button";
    refreshBtn.className = "flux-icon-btn";
    refreshBtn.title = "Refresh qualities";
    refreshBtn.textContent = "↻";

    const closeBtn = document.createElement("button");
    closeBtn.type = "button";
    closeBtn.className = "flux-icon-btn";
    closeBtn.title = "Close";
    closeBtn.textContent = "✕";

    header.appendChild(dot);
    header.appendChild(title);
    header.appendChild(refreshBtn);
    header.appendChild(closeBtn);

    const body = document.createElement("div");
    body.className = "flux-menu-body";

    menuEl.appendChild(header);
    menuEl.appendChild(body);
    root.appendChild(menuEl);

    const state = {
      video,
      anchorButton,
      menuEl,
      loading: true,
      result: null,
      error: null
    };
    activeMenu = state;

    refreshBtn.addEventListener("click", () => void runProbe(state, true));
    closeBtn.addEventListener("click", closeMenu);

    const entry = trackedVideos.get(video);
    if (entry) {
      entry.button.classList.add("flux-active");
    }

    positionMenu();
    void runProbe(state, false);
  }

  document.addEventListener("pointerdown", (e) => {
    if (!activeMenu) {
      return;
    }
    const path = typeof e.composedPath === "function" ? e.composedPath() : [];
    if (path.includes(activeMenu.menuEl) || path.includes(activeMenu.anchorButton)) {
      return;
    }
    closeMenu();
  }, true);

  document.addEventListener("keydown", (e) => {
    if (e.key === "Escape" && activeMenu) {
      closeMenu();
    }
  }, true);

  const mutationObserver = new MutationObserver(scheduleSync);
  mutationObserver.observe(document.documentElement, {
    childList: true,
    subtree: true,
    attributes: true,
    attributeFilter: ["src", "style", "class", "hidden"]
  });

  window.addEventListener("scroll", scheduleSync, true);
  window.addEventListener("resize", scheduleSync, true);
  window.addEventListener("popstate", scheduleSync, true);
  window.addEventListener("hashchange", scheduleSync, true);
  window.addEventListener("yt-navigate-finish", scheduleSync, true);
  window.addEventListener("yt-page-data-updated", scheduleSync, true);
  document.addEventListener("fullscreenchange", scheduleSync, true);
  document.addEventListener("webkitfullscreenchange", scheduleSync, true);

  setInterval(scheduleSync, 750);
  mountHost();
  syncVideos();
})();
