# Haul — full context for AI agents

Read this whole file before changing anything. It records what the project is, every decision the
owner made and why, how the code works, how to build, test and release it, what went wrong before,
and what is left to do. Last updated 2026-12-10 (v0.1.0, first complete Mac build).

---

## 1. What Haul is and who it is for

Haul is a **macOS download manager in the spirit of Internet Download Manager (IDM)**, which only exists
for Windows. The owner (GitHub `abhinashgiri`) wanted something "exactly as efficient and competitive
as IDM", built natively for Mac, that they can **share as a single installer with friends who are not
developers**.

The three things that matter most to the owner, in order:
1. **Catching downloads from the browser** the way IDM does.
2. **YouTube (and other sites) at high quality** — 720p, 1080p, 1440p, 4K — which other downloaders
   struggle with. Only **public videos people watch online**. No purchased/rented content, **no DRM
   circumvention, ever** (owner agreed explicitly).
3. **Raw download speed** — multi-connection, resumable downloads.

A **Windows version** is planned next (see §11).

## 2. Decisions the owner made (do not re-litigate without asking)

| Decision | Detail |
|---|---|
| Distribution | Direct download DMG, **unsigned for now** (ad-hoc signature). Friends do the one-time *System Settings › Privacy & Security › Open Anyway*. Apple Developer ID ($99/yr) for signing + notarization is deferred. |
| Not the Mac App Store | Guideline 5.2.3 forbids downloading from YouTube etc. without permission; 2.5.2 forbids yt-dlp self-updating. An App Store "lite" (no video sites) was offered; not chosen. |
| Browser extension install | **"Load unpacked" in Developer mode** with a read-me, accepted by the owner. No Chrome Web Store listing for now. Haul's setup window makes this as easy as possible (§6.4). |
| Single self-contained package | Friends must not need Homebrew/Terminal. All helpers (yt-dlp, ffmpeg, ffprobe, QuickJS) are bundled inside the app, universal (Apple Silicon + Intel), macOS 13+. |
| Repo | `github.com/abhinashgiri/haul`, **private**. The DMG goes in **GitHub Releases**, not in git. |
| Name | "Haul" is a working name. Bundle id `app.haul.Haul`. |

## 3. Status (v0.1.0)

Done and tested on the owner's Mac (Mac Studio, Apple M4 Max, macOS 26.5.1, ~400 Mbit/s line):
- Download engine, CLI tool, SwiftUI app with menu bar, Chrome/Edge/Brave/Arc extension,
  extension setup window, bundled helpers, universal DMG with read-me.

**Not yet verified:** running on an **Intel Mac** (the dev Mac has no Rosetta) and on **macOS 13–15**
(binaries are built with minimum 13.0, checked with `otool`, but never run there).

## 4. Repository layout

```
Package.swift                 SwiftPM: HaulCore (library), haul (CLI), HaulApp (app). macOS 13+, tools 5.10.
Sources/HaulCore/             Engine + media logic, no UI. Shared by CLI and app.
  SegmentedDownload.swift     THE engine (see §5).
  Prober.swift                First request: size, range support, validators, file name.
  Models.swift                RemoteInfo, Segment, PersistedState, DownloadProgress, HaulError.
  Media.swift                 yt-dlp JSON models + QualityPicker (which formats make each quality).
  MediaDownload.swift         Video pipeline: yt-dlp info → our engine for streams → ffmpeg join.
  Tools.swift                 Finds/runs helpers (yt-dlp, ffmpeg, qjs, deno); ChildProcess runner.
  Format.swift                Bytes/speed/duration formatting, size parsing.
Sources/haul/main.swift       CLI: `haul URL`, `-c N`, `-o`, `-d DIR`, `-l LIMIT`, `-H header`, `-q`, `--info`,
                              `--fixed`, `-f/--quality 1080|4k|best|audio|mp3`, `--list`, `--video`.
Sources/HaulApp/              SwiftUI app.
  HaulApp.swift               App scenes (main Window, Settings, extension-setup Window, MenuBarExtra), AppDelegate.
  DownloadStore.swift         @MainActor queue/state machine, persistence, scheduling, HostMemory, FileMarks.
  DownloadItem.swift          Persisted item model + FileCategory.
  MainWindow.swift            Sidebar (All/Active/Completed/Unfinished/categories), list, toolbar, first-run hook.
  DownloadRow.swift           Row with IDM-style per-connection SegmentBar.
  AddDownloadSheet.swift      Add dialog: probes link, quality picker for video pages, playlists.
  BrowserBridge.swift         Local HTTP server for the extension (see §6.3).
  ExtensionSetup.swift        Extension folder sync, browser detection, setup window, connection status.
  AppServices.swift           AppActions (browser/haul:// adds), ClipboardWatcher, ToolUpdater.
  Settings.swift, SettingsView.swift   Prefs keys/defaults and the Settings window (General/Video/Browser/Schedule).
BrowserExtension/             Manifest V3 extension (Chromium). background.js, content.js/css, popup.
Resources/Info.plist          Bundle id app.haul.Haul, version 0.1.0, min macOS 13, URL scheme haul://.
Resources/Read Me First.txt   End-user install guide, copied into the DMG.
scripts/build-app.sh          Builds dist/Haul.app. Flags: --universal, --bundle-tools.
scripts/build-vendor.sh       Builds/fetches bundled helpers into vendor/bin (see §8).
scripts/make-dmg.sh           dist/Haul-<version>.dmg (app + Applications link + read-me).
scripts/make-icon.swift       Draws the app icon iconset.
Tests/rangeserver.py          Local test HTTP server (throttling, drops, no-ranges, connection limits).
Tests/extension/              Playwright end-to-end test of the extension against the running app.
vendor/bin/  (git-ignored)    Built helpers. dist/, .build/ also ignored.
```

## 5. The download engine (`SegmentedDownload.swift`)

How it beats single-connection downloaders, and matches aria2/IDM:
- **Probe** (`Prober`): `GET` with `Range: bytes=0-0` and `Accept-Encoding: identity`. 206 → read total from
  Content-Range; 200 → size from Content-Length, no ranges; 416 → empty file. File name from
  Content-Disposition only if present, else last URL path component (fixes a ".txt" bug).
- **One URLSession per worker** so each worker gets its own TCP connection (HTTP/2 would otherwise
  multiplex everything onto one connection and gain nothing).
- **Dynamic re-splitting**: when a worker finishes, it takes over half of the largest remaining segment
  (split at the midpoint). No slow "tail" at the end. Min segment 512 KB.
- **Writes with `pwrite`** into a pre-sized file (`ftruncate`) → no merge step.
- **Resume**: state JSON (`<name>.haul-state`) saved every second next to `<name>.haul`. `If-Range` with a
  strong ETag or Last-Modified so a changed file is never mixed. `resumeKey` lets resume survive expiring
  signed URLs (YouTube).
- **Adaptive connections** (default on): start with 1 connection (or the per-host count remembered in
  `HostMemory`, UserDefaults key `hostConnections`), double while each doubling gives ≥15% more speed,
  otherwise revert and hold (10 s, doubling up to 120 s). On server errors with >1 worker, retire that
  worker and lower the ceiling. Never fails while one connection still works. Reason: some servers
  (OVH, many CDNs) throttle or ban IPs that open many connections — both aria2 and the first Haul crawled there.
- **Speed limit**: token bucket (burst = rate/4) using task suspend/resume.
- `maxRequestSize`: caps each HTTP request (YouTube needs ~10 MB chunks or it throttles).
- Retries with backoff (maxRetries 8), timeout 30 s. Options default: up to 8 connections.

## 6. Video, app, bridge, extension

### 6.1 Video pipeline (`Media.swift`, `MediaDownload.swift`)
1. `yt-dlp --dump-json --no-playlist` (+ `Tools.ytdlpBaseArguments`) → `MediaInfo`.
2. `QualityPicker` groups formats by height+fps. Codec preference: **H.264 up to 1080p** (plays in
   QuickTime everywhere); above 1080p **AV1 if the Mac hardware-decodes it** (`VTIsHardwareDecodeSupported`),
   else VP9. Audio: best stereo AAC, excluding DRC tracks. Default quality 1080, prefers QuickTime-playable.
3. Direct HTTP streams are downloaded **by our engine in parallel** (video gets full connections, audio
   max(2, n/2)), with yt-dlp's `http_headers`, `http_chunk_size`, resumeKey `<videoid>-<formatid>`.
4. `ffmpeg -c copy -movflags +faststart -tag:v avc1` joins video+audio (no re-encode). M4A: `-vn -c copy`.
   MP3: libmp3lame `-q:a 0`. Title/artist metadata added.
5. Fallback: if formats are HLS or refuse direct download, run yt-dlp itself (`--progress-template` parsed).
- Output names: `Title [1080p60].mp4`, `Title.mp3`. Temp work dir `<dir>/.haul-media/<id>-<option>`, removed after.
- **JavaScript runtime**: YouTube requires yt-dlp to solve JS challenges. yt-dlp prefers Deno. Haul bundles
  **QuickJS 0.18.0**; `ytdlpBaseArguments` passes `--no-js-runtimes --js-runtimes quickjs:<path>` when Deno
  is absent, plus `--ffmpeg-location`. **QuickJS must be ≥0.12** (0.10.1 took 78–85 s per lookup vs ~10 s).

### 6.2 App (`HaulApp`)
- SwiftUI, macOS 13+. Main window + Settings + menu bar extra (shows live total speed) + setup window.
- Persistence: `~/Library/Application Support/Haul/downloads.json` (debounced). Active items become queued on load.
- Helpers: on launch `ToolUpdater.installBundledTools()` copies `Contents/Resources/bin/*` to
  `~/Library/Application Support/Haul/bin` (so yt-dlp can self-update there, daily, `--update-to stable`).
  `Tools.find` order: App Support bin → bundle Resources/bin (also found from `Contents/Helpers` for the CLI)
  → /opt/homebrew/bin → /usr/local/bin → PATH. **`HAUL_BUNDLED_ONLY=1`** skips Homebrew/PATH (simulates a friend's Mac).
- Finished files get `com.apple.quarantine` (`0081;%08x;Haul;UUID`) and `kMDItemWhereFroms`, like Safari.
- Keeps the Mac awake while downloading (`ProcessInfo.beginActivity`); optional sleep when all done (`pmset sleepnow`).
- Clipboard watcher (1 s poll) offers copied links. `haul://add?url=...` URL scheme (handy for testing:
  `open "haul://add?url=..."`).
- Prefs keys (`Settings.swift`): downloadFolder (~/Downloads), maxSimultaneous 3, connections 8, speedLimitKB 0,
  watchClipboard true, browserIntegration true, askBeforeBrowserDownloads true, defaultQuality "1080",
  sortIntoFolders false, whenDone "nothing", scheduleEnabled false, scheduleTime 7200, autoUpdateTools true,
  notifyOnComplete true. Also: extensionSetupShown, extensionLastSeen, hostConnections, toolsLastUpdateCheck.
- The CLI lives at `Contents/Helpers/haul`, NOT `Contents/MacOS/haul`: the file system is case-insensitive and
  it would overwrite the `Haul` app binary.

### 6.3 Browser bridge (`BrowserBridge.swift`)
- `NWListener` on **127.0.0.1:17823** only. Accepts requests only with an extension `Origin`
  (`chrome-extension://`, `moz-extension://`, `safari-web-extension://`); web pages get 403.
- Routes: `OPTIONS *` (CORS, incl. `Access-Control-Allow-Private-Network`), `GET|POST /ping`
  → `{"app":"Haul","version":"0.1.0"}` (also records `extensionLastSeen`), `POST /add` with JSON
  `{url, filename?, referrer?, cookies?, userAgent?, pageTitle?, direct?}`.
- `/add` → `AppActions.receivedFromBrowser`: if ask-before is off (or `direct`) and not a video page, it probes
  the URL (to get the server's file name) and starts at once; otherwise opens the Add dialog.

### 6.4 Extension (`BrowserExtension/`, MV3) and setup
- `background.js`: **`chrome.downloads.onCreated`** catches every new http(s) download: checks settings
  (enabled, minSizeMB, skipExtensions) and that Haul answers `/ping` (cached 15 s), then
  `downloads.cancel` + sends to Haul with cookies (`chrome.cookies`) + `downloads.erase`. If Haul is not running
  the browser downloads normally. Context menus: link / media / "Download video on this page". Pings on
  install and on browser startup so the setup window can show "Connected".
- `content.js`: "↓ Download" overlay button on `<video>` elements ≥240×135 (found via `elementsFromPoint`),
  sends `src` or the page URL; toasts.
- Popup: settings + connection status.
- **Setup flow** (`ExtensionSetup.swift`): Haul keeps the extension at
  `~/Library/Application Support/Haul/Browser Extension` (fixed path; files refreshed from the bundle on every
  launch, so the extension updates with Haul after a browser restart). The setup window opens on first launch
  (and via Haul menu › Set Up Browser Extension…, or Settings › Browser). "Open in <browser>" opens that
  browser's extensions page, reveals the folder in Finder, and copies its path for ⌘⇧G in the Load unpacked dialog.
  Status turns green when the extension pings.

## 7. Build

Requirements on the build Mac: Xcode Command Line Tools (Swift 6.3 used; full Xcode NOT required), Homebrew
`cmake` and `nasm` (for build-vendor), `node` only for the extension test.

```bash
swift build -c release                         # quick dev build (arm64)
scripts/build-app.sh                           # dist/Haul.app, host arch, uses Homebrew helpers at runtime
scripts/build-app.sh --universal --bundle-tools   # release app: arm64+x86_64, helpers from vendor/bin
scripts/make-dmg.sh                            # dist/Haul-0.1.0.dmg (~49 MB)
```
Bump the version in `Resources/Info.plist` (CFBundleShortVersionString/CFBundleVersion) and
`BrowserExtension/manifest.json` together.

## 8. Bundled helpers (`scripts/build-vendor.sh SOURCE_DIR [qjs]`)

| Helper | Version | Source | Notes |
|---|---|---|---|
| yt-dlp | 2026.12.06 | official `yt-dlp_macos` (universal), checked against `SHA2-256SUMS` | ~37 MB; self-updates in App Support |
| QuickJS | 0.18.0 | built from source tarball, sha256 `28bcd89aa3683fd2a946537e5ce3f11cc46b5cbf3383c7561aaef3df5ff9f1dd` | CMake target is **`qjs_exe`** (target `qjs` is the library). Official prebuilt Mac binaries need **macOS 26** — don't use them. |
| ffmpeg + ffprobe | 8.0 | source, minimal LGPL config, static, `--disable-network`, `--disable-autodetect` | Only the needed demuxers/muxers/decoders/parsers/bsfs; no lavfi (so `-f lavfi` tests fail by design) |
| LAME | 3.100 | source, static | macOS fix: remove `lame_init_old` from `include/libmp3lame.sym` |

SOURCE_DIR must contain `ffmpeg.tar.xz` (8.0), `lame.tar.gz` (3.100), `yt-dlp_macos`, `SHA2-256SUMS`; the QuickJS
tarball is downloaded and checked if missing. Full run ≈10–15 min (ffmpeg twice). `qjs` argument refreshes only
yt-dlp + QuickJS. All outputs are universal with minimum macOS 13.0 (yt-dlp: 10.13/11.0) and link only system libraries.
Licensing: ffmpeg/LAME are LGPL (we link statically into separate executables, not into Haul) — keep the config LGPL
(no `--enable-gpl`/`--enable-nonfree`); mention licenses before any public release.

## 9. Testing

**Engine (local, reproducible):**
```bash
python3 -I Tests/rangeserver.py --port 8765 --per-conn 4M DIR   # throttles each connection like real servers
.build/release/haul -c 8 -d /tmp/out http://127.0.0.1:8765/file.bin
```
Options: `--drop P` (random disconnects), `--no-ranges`, `--reject-over N` (503 above N transfers),
`--slow-over N` (punish >N connections), `GET /_connections` (count client ports).

**Video, as a friend's Mac would run it:**
```bash
HAUL_BUNDLED_ONLY=1 PATH=/usr/bin:/bin dist/Haul.app/Contents/Helpers/haul --list "https://www.youtube.com/watch?v=aqz-KE-bpKQ"
HAUL_BUNDLED_ONLY=1 PATH=/usr/bin:/bin dist/Haul.app/Contents/Helpers/haul -f 1080 -d /tmp/out "<same url>"
```
Test video: Big Buck Bunny 60fps 4K (`aqz-KE-bpKQ`, public, Blender Foundation). Verify with the bundled ffprobe.

**Extension end-to-end:** see the header of `Tests/extension/run.sh` (needs Haul running, `npm install` +
`npx playwright install chromium` once, and temporary prefs). Prints PASS/FAIL. Restore prefs afterwards.

**Results so far (M4 Max):**
| Test | Result |
|---|---|
| 100 MB, server limits 4 MB/s per connection | 1 conn 26 s; 8 conns 3.3 s (aria2 3.8 s); 16 conns 1.7 s (aria2 1.9 s); curl 26.2 s |
| Blender 321 MB from CDN | Haul 6.2 s = curl 6.2 s = aria2 6.4 s (line speed); sha256 matched Blender's |
| Flaky server, no-range server, odd size, empty file, duplicate names, 404 | all correct |
| Ctrl-C pause and `kill -9` mid-download, then resume | resumes, checksum correct |
| Adaptive: server punishing >1 conn / rejecting >4 | 15.0 s (best 13 s) / 8.0 s (best 6.5 s); normal server pays ~3–4 s ramp on first visit |
| YouTube with bundled helpers only | lookup ~10 s; 720p60 16 s; 1080p60 19 s (h264 1920×1080 60fps + aac); 4K60 32 s (av1 3840×2160 + aac); MP3 15 s |
| YouTube vs yt-dlp | 4K AV1: Haul 18 s vs yt-dlp 27.9 s; 1080p60: 9.4 s vs 9.1 s (yt-dlp -N 8) |
| Extension | link download caught (byte-identical), video button, web pages refused by bridge |
| Bridge security (curl) | Origin https://evil.example → 403; no Origin → 403; extension Origin → 200 |

There are **no XCTest unit tests yet** (the dev Mac has only Command Line Tools). Adding a `swift test` target
for Prober/QualityPicker/segment splitting would be worthwhile.

## 10. Pitfalls already hit (don't repeat)
- Extension `fetch` to `/ping` with GET was refused from the service worker in some cases → use **POST** for ping.
- `chrome.downloads.onDeterminingFilename` did not reliably intercept → use **`onCreated`** + cancel + erase.
- QuickJS: wrong CMake target (`qjs` vs `qjs_exe`); 0.10.x far too slow; official Mac builds require macOS 26.
- `cp haul Contents/MacOS/haul` overwrote `Haul` (case-insensitive FS) → CLI lives in `Contents/Helpers`.
- Hetzner speed-test servers drop URLSession/aria2 TLS connections (curl works) — not a Haul bug; avoid for tests.
- OVH punishes multiple connections per IP — reason for the adaptive ramp. Don't benchmark against it.
- `timeout` command doesn't exist on macOS; zsh doesn't word-split `$var`.
- Driving the Add sheet by synthetic typing dismissed it; use `open "haul://add?url=…"` to test adds.
- The Add sheet auto-probes a link already on the clipboard (sends one request to that site) — by design, but be
  aware when testing.
- In this setup, AI agents may be blocked from running build scripts on downloaded sources or running downloaded
  binaries; ask the owner to run `scripts/build-vendor.sh` and paste the output.
- `SegmentedDownload` and the CLI still produce some Swift 6 concurrency warnings (builds fine in Swift 5 mode).

## 11. What's next (prioritized)
1. **Real-world checks**: run the DMG on an Intel Mac and on macOS 13/14/15; test Gatekeeper "Open Anyway" flow
   from a downloaded DMG on a clean Mac.
2. **Windows version** (owner asked for it after the Mac app). Recommended plan:
   - Native **C# / .NET 8+ with WinUI 3** (or WPF), same architecture: engine port (HttpClient with one handler
     per connection, ranges, dynamic re-splitting, `RandomAccess.Write` into pre-sized file, JSON state, adaptive
     connections), same media pipeline with `yt-dlp.exe`, ffmpeg (LGPL Windows build) and QuickJS
     (`qjs-windows-x86_64.exe` exists in quickjs-ng releases — check its sha256/requirements first).
   - **Reuse the browser extension unchanged** by keeping the same bridge protocol on 127.0.0.1:17823.
   - Installer: MSIX or Inno Setup; SmartScreen warns unless signed (Azure Trusted Signing ≈ $10/month).
   - E2E testing: GitHub Actions `windows-latest` runners (engine tests, Playwright extension test) and/or a
     Windows 11 ARM VM in UTM on the Mac.
3. **Signing + notarization** when the owner buys an Apple Developer ID: hardened runtime, sign each helper in
   Resources/bin individually (no `--deep` for distribution), `notarytool`, staple; then **Sparkle** auto-updates.
4. **Safari extension** (needs full Xcode: Safari Web Extension target in an app container).
5. **Firefox** packaging (MV3 works with small manifest changes; sign via addons.mozilla.org, unlisted).
6. Chrome Web Store (unlisted) to allow IDM-style one-click install via External Extensions JSON — optional;
   owner currently prefers Load unpacked.
7. Smaller: site grabber, FTP (URLSession has no FTP), localization, unit tests, first-download ramp cost
   (start at 2–4 connections for hosts known to be friendly?).

## 12. Working with the owner
- Explain in plain language; the owner wants results and short, clear instructions (full copy-paste commands
  that work from their home folder or the repo folder, never `sudo`).
- Ask before outward-facing actions (publishing releases, making the repo public, store submissions).
- Keep the no-DRM / public-videos-only line.
