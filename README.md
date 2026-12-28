# Flux Download Manager

[English](README.md) | [فارسی](README.fa.md)

[![CI](https://github.com/omidgharaee/flux/actions/workflows/ci.yml/badge.svg)](https://github.com/omidgharaee/flux/actions/workflows/ci.yml)
[![Release](https://github.com/omidgharaee/flux/actions/workflows/release.yml/badge.svg)](https://github.com/omidgharaee/flux/actions/workflows/release.yml)

**Flux Download Manager** is an open-source, high-performance Windows desktop download manager built with **.NET 10**, **.NET MAUI**, **Blazor Hybrid**, and **EF Core / SQLite**. It runs a native .NET multi-connection transfer engine with no local web server, paired with a Chrome & Edge browser extension for download handoff, media quality detection, YouTube/HLS/DASH video downloading, and MP3 audio extraction.

---

## Features

### High-Speed Transfer Engine
- **Parallel Ranged Downloads**: 1–32 connections per file (automatically selects a hardware-appropriate default based on CPU/RAM) and 1–6 simultaneous downloads (default: 3).
- **Adaptive Work-Stealing & Stall Rescue**: Automatically splits slow segments across idle workers, rescues stalled pre-header sockets and slow tails before timeout, and backs off cleanly on HTTP `429` rate limits.
- **Happy Eyeballs IPv4/IPv6 Racing**: Rotates and races CDN IP addresses so stalled IPv6 routes never block connection startup.
- **Zero-Copy Offset Writes**: Writes chunks asynchronously directly to their target offsets via `RandomAccess` with pooled buffers and write coalescing — no final merge/copy pass for HTTP downloads.
- **Smart Resume & Redirects**: Validates strong `ETag`, `Last-Modified`, `If-Range`, and `Content-Range`; falls back to single-stream or unknown-length EOF streaming when servers lack `Range` support; reuses resolved redirect destinations and automatically refreshes expired signed URLs (`403`/`410`).
- **Crash-Safe Persistence**: Saves transactional SQLite checkpoints (`downloads.db`) every 2 seconds, on pause, and on exit. Unfinished downloads safely resume on restart.
- **Configurable Retries**: Exponential-backoff retry budget (0–20 attempts) for transient network errors, timeouts, `408`, `429`, and `5xx` responses; permanent errors (`404`, etc.) fail immediately.

### Multi-Network / Multi-ISP Aggregation
- **Active Adapter Discovery**: Automatically detects internet-capable `Ethernet`, `Wi-Fi`, `Cellular`, and `VPN/PPP` adapters (excluding loopback and local-only virtual switches).
- **Per-Download Pinning & Aggregation**: Bind a download to a specific interface or aggregate multiple interfaces across parallel ranged segments, with seamless automatic failover if an adapter disconnects or hits an IP-locked `403`.

### YouTube, Web Video & MP3 Extraction
- **Native C# Media Engine**: Built-in YouTube (`youtube.com`, `youtu.be`, Shorts, Embed, Live URLs), HLS (`.m3u8`, including byte-range & AES-128 encrypted segments), DASH (`.mpd` static manifests), and direct video probing — no third-party extraction service or external `yt-dlp` binary required.
- **Sandboxed Player Script Evaluation**: Extracts and evaluates YouTube signature and `n`-parameter transforms via AST dependency slicing (Acornima) inside an isolated, memory/time-bounded `Jint` sandbox with zero CLR, filesystem, or network access.
- **Browser Session Rescue**: When anonymous YouTube requests hit `LOGIN_REQUIRED` / bot checks, the extension can extract the page's player seed and pass it securely through the native bridge while preserving audio tracks.
- **MP3 & Video Muxing**: Uses bundled `FFmpeg` / `ffprobe` to convert audio streams to MP3 or mux separate high-resolution video + audio streams into `.mkv` / `.mp4`.

### Browser Integration (Chrome & Edge)
- **Automatic Download Handoff**: Temporarily pauses browser downloads matching your customizable extension allowlist (`zip`, `rar`, `7z`, `exe`, `pdf`, `mp4`, `mp3`, etc.) and asks to hand them off to Flux; declining resumes the download in the browser. Even if Flux is closed, the native bridge launches it on demand.
- **Floating Video Overlay**: Displays a **Download** button (with the Flux icon) on real web video players with a quality selector and one-click **MP3 · Audio only** option, while automatically filtering out thumbnail hover previews (Google Search, YouTube homepage/sidebar, link-wrapped cards, and decorative background loops).

### Scheduler, Batch & Desktop UX
- **Scheduler** opens the schedule manager. Give a queue a name, choose a local date or weekdays and set the time with AM/PM. Start now runs the unfinished files, Stop pauses that queue, and Remove keeps files on disk. To resume automatic starts, edit the schedule and enable it. New files use the next selected occurrence. Completed files are never downloaded again automatically.
- In single and batch dialogs, turn on scheduling in the **Scheduler** tab. Choose a one-time start or select or create a saved schedule. Flux needs to be running, including in the tray. Optional shutdown is off by default. It requires successful completion and no other active transfers, and can be cancelled during the 60-second countdown.
- **Persistent Scheduler**: Schedule downloads for a specific local date/time via Hangfire + SQLite (`Sequential` or `Parallel` queue mode), with **Start Now**, **Edit Schedule**, **Cancel All Schedules**, and **Start Cancelled**.
- **Batch Add**: Paste multiple URLs, import from a `.txt` file, or scrape links from any web page (`Discover Links`) with concurrent remote size checking.
- **Proxy Support & Credential Security**: `Direct`, `System`, or `Manual` (`HTTP`, `HTTPS`, `SOCKS5`) proxies globally or per download. Proxy passwords are encrypted via Windows `SecureStorage` and never stored in SQLite.
- **Modern Bilingual Desktop UI**: Full **English (LTR)** and **Persian (RTL)** interface with bundled `Vazirmatn` fonts, **System / Dark / Light** themes synced with the native Windows title bar, **Minimal** compact mode, **System Tray** background mode, optional Windows startup (`--startup`), global `Ctrl+V` clipboard paste shortcut, custom **Temporary Directory** (with cross-volume atomic move), and a post-download completion window (**Open File** / **Show in Folder**).

---

## Installation (Windows x64)

1. Download **`Flux-Installer.exe`** from the [GitHub Releases](https://github.com/omidgharaee/flux/releases) page.
2. Run **`Flux-Installer.exe`** and follow the setup wizard (per-user install, no administrator privileges required).
   - The installer is **self-contained** and bundles the .NET 10 runtime, Windows App SDK, `DownloadManager.BrowserBridge`, `BrowserExtension`, and `FFmpeg`/`ffprobe`.
   - **Requirement**: Windows 10/11 (x64) with **Microsoft Edge WebView2 Runtime** (pre-installed on Windows 11 and modern Windows 10).

---

## Returning to an older version

Close Flux and back up your settings and download history. Run the older release's installer rebuilt with downgrade support. Check both versions in the warning and choose **Yes** to continue or **No** to keep the current version. Silent downgrades return code 1638. Previously distributed installers still enforce their original version checks.

## Installing the Google Chrome / Microsoft Edge Extension

1. **Run Flux once** after installing (or building). On startup, Flux automatically registers the Native Messaging host (`com.flux.downloadmanager`) in the Windows Registry for both Chrome and Edge (`HKCU\Software\Google\Chrome` and `HKCU\Software\Microsoft\Edge`, pinned to extension ID `bhcpnjjgcelccaoikjjjkhelmchpipje`).
2. Open your browser's extensions page:
   - **Google Chrome**: navigate to `chrome://extensions`
   - **Microsoft Edge**: navigate to `edge://extensions`
3. Turn on **Developer mode** (toggle in the top-right or left sidebar).
4. Click **Load unpacked** and select the extension folder:
   - Inside Flux, go to **Settings → General → Browser Integration** and click **Open Extension Folder** — this opens the exact `BrowserExtension` folder to select.
   - *(Alternatively, extract `Flux-Browser-Extension-v*.zip` from the Release page, or select `browser-extension/` if running from source.)*
5. When updating Flux to a newer version, open `chrome://extensions` or `edge://extensions` and click the **Reload** (`↻`) button on the **Flux Download Manager** card.

### Notes on Browser Integration
- Select several links on a page and choose **Download All Links with Flux** from the context menu. Review the format and size, select the rows you want, then add them now or schedule them. A dash means the site did not provide enough information. After updating the unpacked extension, reload it and refresh open tabs.
- Right-click an HTTP or HTTPS link and choose **Download with Flux** to open the download dialog. This also works for links without a file extension.
- **File Types Allowlist**: Customize which extensions are intercepted under **Settings → File Types** (comma, space, or newline separated; leading dots are optional; an empty list disables automatic file interception).
- **Exclusions**: Incognito/InPrivate downloads, downloads started by other extensions, `blob:`/`data:` URLs, and browser downloads that finish before being paused stay in the browser.

---

## Building from Source

### Prerequisites
- Windows 10/11 x64
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (`10.0.102` or newer `10.0.x`, configured in [`global.json`](global.json))
- `.NET MAUI` Windows workload:
  ```powershell
  dotnet workload install maui-windows
  ```
- **WiX Toolset v6** (only required to build `Flux-Installer.exe`):
  ```powershell
  dotnet tool install --global wix --version 6.0.2
  wix extension add -g WixToolset.UI.wixext/6.0.2
  ```

### Run Locally
```powershell
./tools/Install-MediaTools.ps1
dotnet run --project src/DownloadManager.App -c Release
```

### Build the Self-Contained Installer
```powershell
# Build Flux-Installer.exe. Enter Y to increase the patch version or press Enter to keep it.
./Build-Installer.ps1

# Or build without modifying version tags in .csproj files
./Build-Installer.ps1 -NoVersionBump
```

The standalone installer is written to `Flux-Installer.exe` in the repository root.

---

## Running Tests

```powershell
# Localization key parity & inline-text audit
python tools/verify_localization.py

# Browser extension unit & preview-filter tests (Node.js)
node tests/browser-extension.test.cjs

# Build native bridge & run full Core/Proxy/Storage/Media/Performance integration suite
dotnet build src/DownloadManager.BrowserBridge/DownloadManager.BrowserBridge.csproj -c Release
dotnet build tests/DownloadManager.Core.Tests/DownloadManager.Core.Tests.csproj -c Release
dotnet run --project tests/DownloadManager.Core.Tests -c Release --no-build

# YouTube & HLS extraction tests (offline fixtures)
dotnet run --project tests/DownloadManager.Core.Tests -c Release --no-build -- --youtube-only
```

Optional flags:
- `--youtube-smoke`: Runs a live YouTube inspection/download smoke test (requires internet access to YouTube).
- `-- --serve`: Starts the local test fixture server and prints a test URL for manual UI verification.

---

## Automated GitHub Releases

This repository includes two GitHub Actions workflows:
- [`.github/workflows/ci.yml`](.github/workflows/ci.yml): Runs localization checks, browser extension tests, core/proxy/storage/media/YouTube tests, and builds the MAUI app on pushes and PRs to `main`.
- [`.github/workflows/release.yml`](.github/workflows/release.yml): Automatically builds, tests, and publishes a GitHub Release whenever a `v*` tag is pushed (or when triggered manually via **Actions → Release → Run workflow**).

To publish a new release:
```powershell
git tag v1.0.0
git push origin v1.0.0
```

The release workflow attaches:
- `Flux-Installer.exe` (self-contained Windows x64 installer)
- `Flux-Installer.exe.sha256` (SHA-256 checksum)
- `Flux-Browser-Extension-v<version>.zip` (ready-to-unpack browser extension)

---

## Project Structure

```text
.github/workflows/                 CI and automated GitHub Release workflows
browser-extension/                 Chrome & Edge MV3 extension (content.js, background.js)
docs/                              Architecture & benchmark notes (performance-analysis.md)
installer/                         WiX v6 MSI & Burn bootstrapper definitions
src/
  DownloadManager.App/             .NET MAUI Windows host, tray service & Blazor Hybrid UI
  DownloadManager.BrowserBridge/   Native Messaging host executable
  DownloadManager.Core/            Transfer engine, EF Core/SQLite store, YouTube/HLS/DASH extractors
tests/
  DownloadManager.Core.Tests/      Self-hosted HTTP/HTTPS/SOCKS5 & media integration suite
  browser-extension.test.cjs       Node.js extension & content-script test suite
tools/
  Install-MediaTools.ps1           Downloads FFmpeg & ffprobe binaries into vendor/MediaTools/
  verify_localization.py           Validates .resx parity and format placeholders
Build-Installer.ps1                End-to-end self-contained publish + WiX installer script
```

---

## Third-Party Notices

See [`tools/MediaTools.NOTICE.txt`](tools/MediaTools.NOTICE.txt) for upstream license details of bundled/runtime media dependencies (**FFmpeg / ffprobe** GPL-3.0 from `BtbN/FFmpeg-Builds`, **Jint** BSD-2-Clause, **Acornima** BSD-3-Clause). See [`docs/performance-analysis.md`](docs/performance-analysis.md) for benchmark notes.
