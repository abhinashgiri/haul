# Haul — full context for AI agents

Read this whole file before changing anything. It records what the project is, every decision the
owner made and why, how the code works, how to build, test and release it, what went wrong before,
and what is left to do. Last updated 2027-01-01 (Mac 0.2.1 and Windows 0.1.3: faster video lookups,
player cache, own user agent, dropped connections and 429/503 handled). Released 2027-01-01: Mac 0.2.2 (`mac-v0.2.2`, Latest: 0.2.1 plus a check for new Haul versions),
Windows 0.1.3 (`windows-v0.1.3`).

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
| Repo | `github.com/abhinashgiri/haul`, **public** (made public 2026-12; Mac 0.2.2 and Windows 0.1.3 released). The DMG goes in **GitHub Releases**, not in git. |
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
  ConnectionRamp.swift        The adaptive connection count's decisions (no clocks/sockets, unit-tested; see §5).
  RetryAfter.swift            Reads the Retry-After header of 429/503 answers.
  Limits.swift                SpeedLimiter (shared token bucket) and ConnectionGate (max connections per server).
  Prober.swift                First request: size, range support, validators, file name.
  Models.swift                RemoteInfo, Segment, PersistedState, DownloadProgress, HaulError.
  Media.swift                 yt-dlp JSON models + QualityPicker (which formats make each quality).
  MediaDownload.swift         Video pipeline: yt-dlp info → our engine for streams → ffmpeg join.
  MediaLookup.swift           One yt-dlp lookup per video: remembered answers (memory only), shared lookups (§6.1).
  Tools.swift                 Finds/runs helpers (yt-dlp, ffmpeg, qjs, deno, the yt-dlp plugin); ChildProcess runner.
  YtDlp.swift                 Haul's unpacked yt-dlp copies: which one runs, leases (file locks), switching, clean-up (§6.2).
  UpdateChecker.swift         Looks for a newer Haul for Mac on GitHub (tags mac-v… only; never installs).
  YtDlpUpdater.swift          Updates it from GitHub releases: checksum, safe unpacking, test start, switch.
  Format.swift                Bytes/speed/duration formatting, size parsing.
  NetworkConfig.swift         Proxy (system/none/manual HTTP or SOCKS5, bypass list), site logins, user agent;
                              Keychain secrets (service "Haul"). Ported from Windows.
  LinkLogins.swift            Passwords typed into links: link stored without password, password in the Keychain.
  FTP.swift                   FTP client (Network.framework): passive, SIZE/MDTM/REST, several connections, resume,
                              tunnelled through the proxy. No FTPS.
  QueueSlots.swift            Which waiting downloads may start (named queues, per-queue limits). Pure logic.
  Queue/                      Retry.swift (RetryPolicy), Scheduler.swift (QueueTimer), Sync.swift (keep up to date
                              verdicts), WhenDone.swift (WhenDoneTracker, LossyArray), ZipPreview.swift (range reads).
  Schedule/TimeOfDay.swift    Time of day + Weekday, saved "HH:mm:ss" like Windows.
  Links/                      WebLink (URL normalising like .NET Uri), LinkEntry, LinkDetection (+ SkipRules), FileNames.
  Lists/                      Batch.swift (file[001-100].zip patterns), LinkLists.swift (import/export: text/JSON/.ef2).
  Grabber/                    SiteGrabber, HtmlLinks, Robots (robots.txt), PageFetcher, GrabberOptions, GrabberProjects.
Sources/haul/main.swift       CLI: `haul URL`, `-c N`, `-o`, `-d DIR`, `-l LIMIT`, `-H header`, `-q`, `--info`,
                              `--fixed`, `-f/--quality 1080|4k|best|audio|mp3`, `--list`, `--video`, `--proxy URL`,
                              `--no-proxy LIST`, `-A/--user-agent`; `ftp://` links too.
Sources/HaulApp/              SwiftUI app.
  HaulApp.swift               App scenes (main Window, Settings, extension-setup Window, MenuBarExtra), Tasks and
                              Downloads menus, AppDelegate.
  DownloadStore.swift         @MainActor queue/state machine, persistence, scheduling, retries, quota, HostMemory, FileMarks.
  DownloadItem.swift          Persisted item model + FileCategory.
  Queues.swift                DownloadQueue, QueueSchedule, WhenDoneAction, QueueStore (pref `queues`).
  KeepUpToDate.swift          SyncChecker: the "keep this file up to date" (synchronization) queue.
  AppPanels.swift             File-exists choice, Download complete box, sounds, when-done countdown, antivirus check.
  MainWindow.swift            Sidebar (All/Active/Completed/Unfinished, queues, kept up to date, categories), list, toolbar.
  DownloadRow.swift           Row with IDM-style per-connection SegmentBar.
  AddDownloadSheet.swift      Add dialog: probes link, quality picker for video pages, playlists, queue, keep up to date,
                              file-exists choice, ZIP preview.
  ZipPreviewView.swift        "Preview contents…" for ZIP links.
  BatchView.swift             Tasks › Add Batch Download….
  GrabberView.swift           Tasks › Site Grabber… and grabber projects.
  PickLinksView.swift         Shared pick list (batch, import, grabber results, bridge /links).
  LinkAdding.swift            Glue: adding many links, pick-list rows/filter, export, GrabberService (scheduled projects).
  NetworkSettingsStore.swift, NetworkSettingsView.swift, SiteLoginsView.swift   Settings › Network.
  BrowserBridge.swift         Local HTTP server for the extension (see §6.3).
  ExtensionSetup.swift        Extension folder sync, browser detection, setup window, connection status.
  HaulUpdates.swift           Weekly update check, banner, notification, Haul › Check for Updates….
  AppServices.swift           AppActions (browser/haul:// adds), ClipboardWatcher, ToolUpdater.
  Settings.swift, SettingsView.swift   Prefs keys/defaults and the Settings window
                              (General/Video/Browser/Network/Queues/Sync).
Sources/haul-js/              Mac only: macOS' JavaScript engine as a small program, for the plugin (§6.1).
YtDlpPlugin/                  Haul's yt-dlp plugin, in both apps: keeps YouTube's prepared player script (§6.1).
BrowserExtension/             Manifest V3 extension (Chromium and Firefox, see §6.4). background.js, rules.js, catch.js,
                              content.js/css, popup; tools/package.mjs (Chromium zip + Firefox .xpi), FIREFOX.md.
Resources/Info.plist          Bundle id app.haul.Haul, version 0.2.2, min macOS 13, URL scheme haul://.
Resources/Read Me First.txt   End-user install guide, copied into the DMG.
Resources/Licenses.txt        Third-party notice (template: build-app.sh fills in versions from vendor/licenses).
Resources/Credits.html        Acknowledgements shown in Haul › About Haul.
scripts/build-app.sh          Builds dist/Haul.app. Flags: --universal, --bundle-tools.
scripts/build-vendor.sh       Builds/fetches bundled helpers into vendor/bin, licences into vendor/licenses (see §8).
scripts/make-dmg.sh           dist/Haul-<version>.dmg (app + Applications link + read-me + Licenses folder).
scripts/make-icon.swift       Draws the app icon iconset.
Tests/HaulCoreTests/          Swift Testing unit tests (181 in 25 suites). Run with Tests/run-tests.sh (see §9).
Tests/rangeserver.py          Local test HTTP server (throttling, drops, no-ranges, connection limits).
Tests/ftpserver.py, proxyserver.py, netserver.py   Local FTP / proxy / network test servers (from windows/tests).
Tests/extension/              Playwright end-to-end test of the extension against the running app.
vendor/bin/  (git-ignored)    Built helpers; vendor/licenses/ their licence texts + BUILDINFO. dist/, .build/ also ignored.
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
- **Adaptive connections** (default on; decisions in `ConnectionRamp.swift`, the same logic as the Windows engine's
  `ConnectionRamp`, ported after 0.1.0): start with 1 connection (or the per-host count remembered in `HostMemory`,
  UserDefaults key `hostConnections`) and double while each doubling gives ≥15% more speed. After a change it waits
  0.25 s, then starts measuring once every connection has received data (or after 3 s: new connections need a TCP/TLS
  round trip first), and measures for at least 1 s (0.1.0: 0.7 s, from the change). A doubling that looks useless is
  measured once more before stepping back, so one stalled second can't pin a download at a low count. Then it goes
  back to the previous count and holds (10 s, doubling up to 120 s) before trying again. While a speed limit holds the
  download back the ramp pauses. When the server refuses a new connection (or an error comes back) with >1 worker,
  retire that worker and lower the ceiling; after a hold, try one connection more. Two such tries refused = a real
  limit, the ceiling stays (so a limit costs at most 2 refused requests more per download). Never
  fails while one connection still works. Reason: some servers (OVH, many CDNs) throttle or ban IPs that open many
  connections — both aria2 and the first Haul crawled there.
- **Speed limits** (`Limits.swift`): `SpeedLimiter` is a token bucket (burst = rate/4) that several engines can
  share; its rate can change while downloads run. An engine pauses its tasks (suspend/resume) for the longest wait
  any of its limiters asks for: `Options.speedLimit` (own) plus `Options.limiters` (shared). The app gives every
  download two: its own per-download limiter (one video's video+audio streams share it, so together they stay at
  the limit and the survivor gets all of it) and one total limiter shared by all running downloads.
  While a limiter holds the download back, the adaptive ramp adds no connections (`ConnectionRamp.limitedBySpeedLimit`);
  in 0.1.0 any per-download limit froze the ramp at its start count.
- **Paced requests under a limit** (`pacedRequestSize`): suspending a URLSession task does not stop the server —
  the kernel keeps buffering (≈13 MB on one localhost connection), which then arrives at once and stalls the
  download for seconds (0.1.0: "20 B/s, 355 h left" between bursts; average right, display awful). So while any
  limiter has a rate, each range request asks for about half a second of data per connection
  (rate / (2 × connections), 128 KB–16 MB) and new tasks stay suspended while throttled. Result: 1 MB/s holds
  0.87–1.12 MB/s in every 3 s window. With several downloads sharing a total limit, short windows can still run
  ~10% over at the start; long runs match.
- **Max connections per server** (`ConnectionGate`, `Options.connectionGate`): counts open connections per host
  (the download's URL host) across all engines sharing the gate. A download's first connection is always allowed
  (forced), extra ones only while under the cap. Fixed-count engines re-try every second to pick up freed slots;
  adaptive ones simply ramp into the room available. 0 = no cap.
- **Adaptive off** (`Options.adaptive = false`, CLI `--fixed`, app toggle): opens all connections at once; still
  backs off when the server errors. HostMemory is only updated by adaptive downloads.
- `maxRequestSize`: caps each HTTP request (YouTube needs ~10 MB chunks or it throttles).
- Retries with backoff (maxRetries 8), timeout 30 s. Options default: up to 8 connections.
- **Dropped connections are not a limit**: a connection that brought ≥512 KB and broke off continues at once. One
  that brought less gets one more try after 0.5 s; twice in a row, or nothing at all, counts as refused. (Until Mac 0.2.2 /
  Windows 0.1.3 a new connection's first early drop counted: with a drop every 1–2 s, 5 of 80 test downloads took 9 s or more instead of 6. Before, every drop cost a connection for good: one drop every 3 s put a download
  at 1 connection, 88 s instead of 13 s.)
- **429/503** (`waitForServer`): a connection that worked until now keeps its range and nothing is asked until
  Retry-After (seconds or date, at most 120 s) is over, else a backoff; then one request goes ahead and the others follow
  when it is answered. Twice within 10 s while others run = a connection limit after all. A refused *new* connection
  doesn't stop the others from asking for their next range. The prober asks up to 3 times more, waiting no longer than
  its timeout in total. `--fixed` / adaptive off: a lowered ceiling still stays for the whole download.

## 6. Video, app, bridge, extension

### 6.1 Video pipeline (`Media.swift`, `MediaDownload.swift`)
1. `yt-dlp --dump-json --no-playlist` (+ `Tools.ytdlpBaseArguments`) → `MediaInfo`. **Once per video**: the Add dialog
   and the download both ask `MediaLookup.shared`, which remembers an answer for 10 minutes (at most 16 answers, under the
   typed address and `webpage_url`; key = SHA-256 of page address + proxy, user agent, bypass list and logins). Requests
   for the same key share one yt-dlp run; when the last one waiting is cancelled (dialog closed), yt-dlp and its children
   are stopped. **Memory only**: the answers contain signed links, never write or log them.
2. `QualityPicker` groups formats by height+fps. Codec preference: **H.264 up to 1080p** (plays in
   QuickTime everywhere); above 1080p **AV1 if the Mac hardware-decodes it** (`VTIsHardwareDecodeSupported`),
   else VP9. Audio: best stereo AAC, excluding DRC tracks. Default quality 1080, prefers QuickTime-playable.
   **Refused links** (403/410, `refusedStatuses`): the engine gives up after two refusals on its last connection, the
   page is looked up once more, and both streams go on with the new links of the same format ids. What is there is kept:
   partial streams by `resumeKey` + size, a complete one by `<stream>.haul-done` ({key, size}). Refused again → yt-dlp
   itself (step 5). Other errors go straight to step 5.
3. Direct HTTP streams are downloaded **by our engine in parallel** (video gets full connections, audio
   max(2, n/2)), with yt-dlp's `http_headers`, `http_chunk_size`, resumeKey `<videoid>-<formatid>`.
4. `ffmpeg -c copy -movflags +faststart -tag:v avc1` joins video+audio (no re-encode). M4A: `-vn -c copy`.
   MP3: libmp3lame `-q:a 0`. Title/artist metadata added.
5. Fallback: if formats are HLS or refuse direct download, run yt-dlp itself (`--progress-template` parsed). For HLS it
   gets the lookup's JSON back on stdin (`--load-info-json -`), so it doesn't look the page up a second time; if that
   fails, yt-dlp runs once more from the page address, in its own folder `again` (a new lookup may cut the video
   differently). **Every** yt-dlp download has `--abort-on-error --abort-on-unavailable-fragments`: else yt-dlp skips
   refused parts and "succeeds" with a broken video. Only `output.<ext>` counts as finished, not `output.f137.mp4`.
   With a speed limit it passes `--limit-rate` (strictest limit at start) and `-N 1`: yt-dlp applies
   `--limit-rate` to each parallel fragment download separately, so `-N 8` would allow 8× the limit.
- yt-dlp's error texts are shown and saved with the download, so links in them are cut to `https://server/…`
  (`MediaDownload.hideLinks`): video links are signed.
- `MediaDownload.limiters`, `.adaptive`, `.connectionGate` are passed to both stream engines. In 0.1.0 video
  downloads ignored the speed limit entirely.
- Output names: `Title [1080p60].mp4`, `Title.mp3`. Temp work dir `<dir>/.haul-media/<id>-<option>`, removed after.
- **JavaScript runtime**: YouTube requires yt-dlp to solve JS challenges. Haul bundles **QuickJS 0.18.0** and its plugin
  uses it first; an installed Deno is only the reserve. `ytdlpBaseArguments`: `--js-runtimes quickjs:<path>`,
  `--no-js-runtimes` before it when Deno is absent, `--plugin-dirs`, `--ffmpeg-location`. **QuickJS must be ≥0.12** (0.10.1
  took 78–85 s per lookup vs ~10 s).
- **Player cache** (`YtDlpPlugin/…/haul_player_cache.py`, the same file on Windows): before each lookup yt-dlp prepares
  YouTube's player script, 3.5 s with QuickJS. The result stays good until YouTube changes the player (every few days), so
  the plugin keeps it: then 0.15–0.3 s. yt-dlp has such a cache but switched off (it never deletes). Folder
  `…/Haul/Player cache` (Windows `%LOCALAPPDATA%\Haul\player-cache`), passed as `HAUL_PLAYER_CACHE`; the newest 4 are
  kept (~5 MB each). The content is **run as a script**: folder 0700, files 0600, a link or someone else's folder is not
  used; SHA-256 on the first line, written to a new file and renamed. The name covers player address + solver version. A
  kept script that is damaged or gives a wrong answer is dropped and redone in the same lookup. No links or cookies in it.
  **Whatever goes wrong, yt-dlp's own solver takes over**: every exception becomes `JsChallengeProviderRejectedRequest`, which
  yt-dlp skips silently. It uses yt-dlp internals (`_get_player`, `_construct_stdin`, `_run_js_runtime`), so after a
  yt-dlp change lookups may get slow again, not fail: run `Tests/player_cache_test.py` with the new version.
- **`haul-js`** (Mac, `Contents/Helpers`, passed as `HAUL_JSC`): prepares the script with JavaScriptCore in 0.5 s instead
  of 3.5 s, for the first lookup after YouTube changed its player. Same output as QuickJS, byte for byte; QuickJS does it
  when haul-js fails. Needs the entitlement `com.apple.security.cs.allow-jit` (without it: 2.1 s), so `build-app.sh` signs it
  again after `codesign --deep`. Checked on macOS 26 only; built for 13.

### 6.2 App (`HaulApp`)
- SwiftUI, macOS 13+. Main window + Settings + menu bar extra (shows live total speed) + setup window.
- Persistence: `~/Library/Application Support/Haul/downloads.json` (debounced). Active items become queued on load.
  Decoded item by item (`LossyArray`): one unreadable entry doesn't lose the list; if any fail, the file is first
  copied to `downloads.json.bad` (`.bad-2`, … if taken). Grabber projects: `…/Haul/Grabber projects/`.
- Helpers: on launch `ToolUpdater.installBundledTools()` copies `Contents/Resources/bin/*` (ffmpeg, ffprobe, qjs) to
  `~/Library/Application Support/Haul/bin`. `Tools.find` order: App Support bin → bundle Resources/bin (also found from
  `Contents/Helpers` for the CLI) → /opt/homebrew/bin → /usr/local/bin → PATH. **`HAUL_BUNDLED_ONLY=1`** skips
  Homebrew/PATH (simulates a friend's Mac); **`HAUL_SUPPORT_DIR=<folder>`** replaces `~/Library/Application Support/Haul`.
- **yt-dlp is unpacked** (`yt-dlp_macos` + `_internal/`), because the one-file program unpacks itself on every start
  (6 s and more, 0.2 s unpacked). The app's copy, `Contents/Resources/yt-dlp` (with a `VERSION` file), runs where it is.
  Newer versions go to `…/Haul/bin/ytdlp/` (`YtDlpStore`; layout in its header comment): one folder per version,
  `current.json` names the one in use. The newest of the two runs, the app's when equal. Every run holds a shared
  `flock` on `locks/<version>.lock` (`Tools.ytdlp()` returns a lease; **always run yt-dlp through it**).
- **yt-dlp updates** (`YtDlpUpdater`, daily, or Settings › Video): newest tag from `releases/latest`, zip + `SHA2-256SUMS`,
  checksum, unpack into `.staging-…` (archives with entries or links leading outside are refused), `--version` must
  answer the right version, `verified.json`, rename to `<version>/`, then `current.json` is replaced while holding the old
  copy's lock exclusively (so not during a lookup or download: then it waits, at the latest until the next launch). Any
  failure leaves the old copy in use. `locks/update.lock`: never two updates at once, also across processes.
- **Old one-file copy** (`bin/yt-dlp`, until 0.2.0): deleted once an unpacked copy is at least as new. If it had updated
  itself past the app's copy it stays in use, and the update runs at launch without waiting for its day.
- Finished files get `com.apple.quarantine` (`0081;%08x;Haul;UUID`) and `kMDItemWhereFroms`, like Safari.
- Keeps the Mac awake while downloading (`ProcessInfo.beginActivity`); optional sleep when all done (`pmset sleepnow`).
- Clipboard watcher (1 s poll) offers copied links. `haul://add?url=...` URL scheme (handy for testing:
  `open "haul://add?url=..."`).
- **Connections and speed (IDM-style)**: Settings › General › *Connections*: files at a time, connections per
  download ("Up to N" when adaptive), *Adapt connections automatically* (on), *Max connections per server*
  (No limit). *Speed limits*: per download and total (None by default; changes apply to running downloads via
  `UserDefaults.didChangeNotification` → `DownloadStore.applyLimitSettings`). The Add dialog has per-download
  *Connections* and *Speed limit* pickers ("Default" = Settings), saved on the item as `connectionLimit` /
  `speedLimitKB` (nil = Settings, 0 = no limit), also applied to every video of a playlist. The queue (`pump`)
  doesn't start another file download from a server whose cap is used up; it starts when one from there ends.
- **IDM parity (ported from Haul for Windows, after 0.1.1)**:
  - **Named queues** (`Queues.swift`, sidebar + Downloads menu + Settings › Queues): main queue always exists; each has
    files at a time (`QueueSlots`), retries (count + wait, `RetryPolicy`), a **schedule** (start, optional stop, every
    day / weekdays / once) and **when done**: nothing / quit Haul / sleep / shut down (30 s countdown). `WhenDoneTracker`
    runs it only once **nothing anywhere** is running or waiting; several queues done at once → strongest action once.
    The old single schedule (whenDone/scheduleEnabled/scheduleTime) is read once to make the main queue.
  - **Keep this file up to date** (sync queue, `SyncChecker`, Settings › Sync): re-checks ETag / Last-Modified / size
    on an interval and re-downloads when changed; optional previous-version backup.
  - **File exists** choice (ask/rename/overwrite/skip), **Download complete** box, sounds, **antivirus** command
    (`[File]` = path), **download quota** (MB per minutes, then wait).
  - **Network** (Settings › Network): proxy system/none/manual HTTP or SOCKS5 with bypass list, user agent, site
    logins (Basic/Digest; user names in prefs, passwords in the Keychain, service "Haul"). Passwords typed into links
    are moved to the Keychain (`LinkLogins`); the list keeps the link without password.
  - **FTP** downloads (`FTP.swift`), several connections and resume.
  - **Tasks menu**: Add Batch Download… (⌘⇧B), Import List… / Export List… (text, JSON, .ef2), Site Grabber… (⌘⇧G,
    robots.txt respected by default) and Grabber Projects (saved, optionally scheduled). All use the shared pick list.
  - Add dialog: queue, keep up to date, file-exists choice, **ZIP preview** (lists the archive via range requests).
- Prefs keys (`Settings.swift`): downloadFolder (~/Downloads), maxSimultaneous 3, connections 8, speedLimitKB 0,
  totalSpeedLimitKB 0, adaptiveConnections true, maxConnectionsPerServer 0,
  watchClipboard true, browserIntegration true, askBeforeBrowserDownloads true, defaultQuality "1080",
  sortIntoFolders false, whenDone "nothing", scheduleEnabled false, scheduleTime 7200 (these three: legacy, migrated),
  queues (JSON, no default), fileExistsAction "ask", showCompleteDialog true, soundOnComplete true, soundOnFail true,
  antivirusEnabled false, antivirusProgram "", antivirusArguments "[File]", quotaEnabled false, quotaMB 500,
  quotaMinutes 60, syncEnabled true, syncIntervalMinutes 1440, syncKeepBackup false, network (JSON NetworkConfig,
  no passwords), linkLogins (JSON array), autoUpdateTools true, notifyOnComplete true. Also: extensionSetupShown,
  extensionLastSeen, hostConnections, toolsLastUpdateCheck, checkForUpdates true, lastUpdateCheck, foundUpdate (JSON
  HaulUpdate), skippedUpdate (version).
- The CLI lives at `Contents/Helpers/haul`, NOT `Contents/MacOS/haul`: the file system is case-insensitive and
  it would overwrite the `Haul` app binary.

### 6.3 Browser bridge (`BrowserBridge.swift`)
- `NWListener` on **127.0.0.1:17823** only. Accepts requests only with an extension `Origin`
  (`chrome-extension://`, `moz-extension://`, `safari-web-extension://`); web pages get 403.
- Routes: `OPTIONS *` (CORS, incl. `Access-Control-Allow-Private-Network`), `GET|POST /ping`
  → `{"app":"Haul","version":"0.1.0"}` (also records `extensionLastSeen`), `POST /add` with JSON
  `{url, filename?, referrer?, cookies?, userAgent?, pageTitle?, direct?}`.
- `POST /links` ("Download all links on this page", same JSON as Haul for Windows):
  `{links: [{url, text?} | "url"], pageUrl?, pageTitle?, referrer?, cookies?, userAgent?}` → `{"ok":true,"count":N}`;
  400 when no usable http(s) link or a page field isn't a string. At most 5000 links, repeats dropped, texts cleaned and
  cut to 300 characters (`BrowserBridge.parseLinks`). Opens the pick-links window (`TaskWindows.showPageLinks`); the
  page's cookies go only to links on the page's own scheme+host (`PageLinks.sameOriginCookies`).
- Requests over 2 MB (Content-Length) get **413**; the rest of the request is read and dropped first (at most 3 s, 8 MB),
  else the connection is reset and the client never sees the answer (the extension then says to select part of the page), the same cap
  Haul for Windows has for /links. Tested with curl against a harness (BrowserBridge.swift + stubs, then a 1 MB cap):
  extension Origin 200, other/no Origin 403, bad JSON 400, oversize body 413, OPTIONS 204 with CORS headers.
- `/add` → `AppActions.receivedFromBrowser`: if ask-before is off (or `direct`) and not a video page, it probes
  the URL (to get the server's file name) and starts at once; otherwise opens the Add dialog.

### 6.4 Extension (`BrowserExtension/`, MV3) and setup
One extension for Chrome/Edge/Brave/Arc/Vivaldi/Opera and **Firefox 140+** (since 0.1.1; Haul for Windows uses the
same one). The code is the same; only the manifest differs, and `node BrowserExtension/tools/package.mjs [--unpacked]`
writes both (`dist/haul-chromium.zip`, `dist/haul-firefox.xpi`). Firefox gets `background.scripts` (event page, not
a service worker) and `browser_specific_settings.gecko` with the add-on id **`haul@haul.app`** (never change it).
`manifest.json` in the repo is the Chromium one. Details and signing steps: `BrowserExtension/FIREFOX.md`.
Changes since 0.1.0 are in `git log --oneline -- BrowserExtension`.
- `background.js`: **`chrome.downloads.onCreated`** catches every new http(s) download. `rules.js` (plain script, no
  browser APIs, unit-tested in `windows/tests/extension/rules.test.mjs`) decides whether Haul takes it
  (`skipReason`: turned off, not http(s), started by an extension, private window unless allowed, form sent with POST,
  paused, bypass key, site exception, file type, minimum size). Then Chromium **pauses** the download while Haul is
  asked (`/add`), and erases it once Haul accepts or resumes it if Haul refuses. Firefox can't pause a download the
  server can't resume, so there it is **cancelled** and, if Haul refuses, started again in Firefox with its cookie
  store (containers), private flag and referrer. Cookies go with `/add` (from the download's own cookie store).
- **Nothing slow before a download is taken over**: settings and the pause are kept in memory (storage.sync with a
  storage.local copy, because Firefox's first storage read can take seconds), every wait is bounded, and whatever
  isn't known in time leaves the download to the browser. Haul's status is kept **warm**: a `/ping` at start-up and
  every **30 s by `chrome.alarms`** (which also wakes Firefox's event page); "running" is trusted 60 s, "not running"
  5 s. If Haul is not running the browser downloads normally.
- **Decision log**: every download's decision (with milliseconds since it appeared and which step was slow) goes to
  `haulLog` (newest 200) in the extension's console (`console.debug("Haul: …")`). Look there first when a download
  went the wrong way.
- **Firefox file names**: when the extension sees a Firefox download, its name is still a temporary GUID (or a guess):
  in Firefox no file name is sent and Haul names the file itself (Content-Disposition, then the URL). In Chromium a
  GUID/empty name counts as no name (`isPlaceholderName`).
- `catch.js` (every frame, document_start) reports **real** (`isTrusted`) modifier keys and clicks, and forms sent
  with POST. **Bypass key** (Alt by default, or Shift/None): held while clicking, the browser keeps the download. In
  Firefox, which ignores Alt-click on links, the extension downloads the Alt-clicked link itself in Firefox (an
  extension-made download, never taken over). **Force key** (Ctrl, ⌘ on a Mac): Haul takes the link even if a rule
  would leave it. Notes are kept per tab, so a key held in one tab doesn't affect another.
- Popup (also the options page): connection status, on/off, **"Pause catching for 5 minutes"** (`pausedUntil` in
  storage.local), **"Never catch on this site"** and a **site exceptions** list (one per line; `example.com` covers its
  subdomains, `*` wildcards), minimum size, skipped file types, private windows, bypass/force keys.
- Context menus: link / media → "Download with Haul"; "Download all links in the selection" (confirm in the page, each
  sent to `/add` with `direct`); **"Download all links on this page"** (sends the page's links, images, videos and
  sounds to `POST /links`, where Haul shows a list to pick from, see §6.3); "Download video on
  this page". `content.js`: "↓ Download" overlay button on `<video>` elements ≥240×135, toasts.
- **Setup flow** (`ExtensionSetup.swift`): Haul keeps the extension at
  `~/Library/Application Support/Haul/Browser Extension` (fixed path; files refreshed from the bundle on every
  launch, so the extension updates with Haul after a browser restart). The setup window opens on first launch
  (and via Haul menu › Set Up Browser Extension…, or Settings › Browser). "Open in <browser>" opens that
  browser's extensions page, reveals the folder in Finder, and copies its path for ⌘⇧G in the Load unpacked dialog.
  Status turns green when the extension pings.
- **Firefox in the setup window** (shown when Firefox is installed, bundle id `org.mozilla.firefox` or
  /Applications/Firefox.app): Firefox keeps only add-ons **signed by Mozilla**, so there is no permanent Load unpacked.
  `build-app.sh` runs `package.mjs` (needs Node on the build Mac) and bundles the Firefox folder as
  `Resources/BrowserExtension-Firefox`, synced to `~/Library/Application Support/Haul/Browser Extension (Firefox)`.
  Until the owner signs the add-on, the window says so plainly and walks through a **temporary** load (gone when
  Firefox quits): "Open Firefox" opens Firefox, copies `about:debugging#/runtime/this-firefox` to paste in the address
  bar (other apps can't open about: pages), and shows manifest.json in Finder; then Load Temporary Add-on… with
  "Copy File Location" for ⌘⇧G. **Once signed** (FIREFOX.md: unlisted on addons.mozilla.org, free, minutes), put the
  signed file in `dist/firefox-signed/` named `…-<extension version>.xpi` (web-ext's output or the downloaded file)
  before `build-app.sh`: it goes in as `Resources/Haul-Firefox.xpi`, and the window shows "Install in Firefox"
  instead (opens the .xpi in Firefox, which asks to add it; it stays). Re-sign for every new extension version.

## 7. Build

Requirements on the build Mac: Xcode Command Line Tools (Swift 6.3 used; full Xcode NOT required), Homebrew
`cmake` and `nasm` (for build-vendor), `node` only for the extension test.

```bash
swift build -c release                         # quick dev build (arm64)
scripts/build-app.sh                           # dist/Haul.app, host arch, uses Homebrew helpers at runtime
scripts/build-app.sh --universal --bundle-tools   # release app: arm64+x86_64, helpers from vendor/bin
scripts/make-dmg.sh                            # dist/Haul-<version>.dmg (0.2.1: ~76 MB)
```
`--bundle-tools` also needs `vendor/licenses` (written by `scripts/build-vendor.sh`; if only that is missing, run
`scripts/build-vendor.sh SOURCE_DIR licenses`, which takes seconds) and fills them into `Contents/Resources/Licenses`.
`make-dmg.sh` copies that folder into the DMG as "Licenses" and refuses an app with helpers but no licences.
Node on the build Mac adds the Firefox extension (§6.4); without it the app just has no Firefox option.
Bump the version in `Resources/Info.plist` (CFBundleShortVersionString/CFBundleVersion) and
`BrowserExtension/manifest.json` together (the extension can also move on its own, as 0.1.1 did).

## 8. Bundled helpers (`scripts/build-vendor.sh SOURCE_DIR [yt-dlp|qjs|licenses]`)

| Helper | Version | Source | Notes |
|---|---|---|---|
| yt-dlp | 2026.12.12 | official `yt-dlp_macos.zip` (unpacked, universal, macOS 11+), version + sha256 pinned in the script | in `vendor/yt-dlp`, 130 MB (zip 56 MB); updated by Haul (§6.2) |
| QuickJS | 0.18.0 | built from source tarball, sha256 `28bcd89aa3683fd2a946537e5ce3f11cc46b5cbf3383c7561aaef3df5ff9f1dd` | CMake target is **`qjs_exe`** (target `qjs` is the library). Official prebuilt Mac binaries need **macOS 26** — don't use them. |
| ffmpeg + ffprobe | 8.0 | source, minimal LGPL config, static, `--disable-network`, `--disable-autodetect` | Only the needed demuxers/muxers/decoders/parsers/bsfs; no lavfi (so `-f lavfi` tests fail by design) |
| LAME | 3.100 | source, static | macOS fix: remove `lame_init_old` from `include/libmp3lame.sym` |

SOURCE_DIR must contain `ffmpeg.tar.xz` (8.0) and `lame.tar.gz` (3.100); the QuickJS tarball and yt-dlp's zip are
downloaded and checked if missing. Full run ≈10–15 min (ffmpeg twice). `qjs` refreshes only yt-dlp + QuickJS, `yt-dlp`
only yt-dlp (seconds; needed once after 0.2.0, whose vendor/bin had the one-file yt-dlp). All outputs are universal with minimum macOS 13.0 (yt-dlp: 11.0) and link only system libraries.
Licensing: ffmpeg/LAME are LGPL (we link statically into separate executables, not into Haul) — keep the config LGPL
(no `--enable-gpl`/`--enable-nonfree`/`--enable-version3`; the script refuses them and checks that ffmpeg's configure
says "LGPL version 2.1 or later"). The script signs ffmpeg, ffprobe and qjs ad hoc (the linker signs only the arm64
half); yt-dlp's files stay exactly as released (its `Python.framework` fails `codesign --verify` on its own, upstream too). The script also writes **`vendor/licenses/`**: `LICENSE-ffmpeg.txt`
(COPYING.LGPLv2.1), `LICENSE-lame.txt` (COPYING), `LICENSE-quickjs.txt` (LICENSE), all taken from the source tarballs;
`BUILDINFO.txt` (exact versions read from the tarballs, source sha256, configure flags, compiler, sha256 of the
binaries); `VERSIONS` (the same for `build-app.sh`); and a copy of `build-vendor.sh` itself as the build recipe
`build-app.sh` fills the versions into `Resources/Licenses.txt` (same approach and wording as
`windows/installer/LICENSES.txt`). The app ships them in `Contents/Resources/Licenses`, the DMG as a "Licenses" folder,
and About Haul mentions them (`Resources/Credits.html`). If you change versions or flags, rebuild or run
`build-vendor.sh SOURCE_DIR licenses` so the notice stays true.

## 9. Testing

**Engine (local, reproducible):**
```bash
python3 -I Tests/rangeserver.py --port 8765 --per-conn 4M DIR   # throttles each connection like real servers
.build/release/haul -c 8 -d /tmp/out http://127.0.0.1:8765/file.bin
```
Options: `--drop P` (random disconnects), `--drop-every S` (one every S seconds, however many run), `--no-ranges`,
`--reject-over N` (503 above N transfers), `--drop-over N[:SIZE]` (close them instead), `--cut-request N:SIZE` (break off one request), `--rate-limit R/S`,
`--reject-first K` with `--reject-skip N`, `--busy A:B` (refuse from second A to B), `--reject-status 429`,
`--retry-after 5|date:5|auto|none`, `--slow-over N` (punish >N connections), `GET /_connections` (count client ports),
`GET /_stats` (requests, refused, sent before Retry-After was over, dropped, most at once).

**Video, as a friend's Mac would run it:**
```bash
HAUL_BUNDLED_ONLY=1 PATH=/usr/bin:/bin dist/Haul.app/Contents/Helpers/haul --list "https://www.youtube.com/watch?v=aqz-KE-bpKQ"
HAUL_BUNDLED_ONLY=1 PATH=/usr/bin:/bin dist/Haul.app/Contents/Helpers/haul -f 1080 -d /tmp/out "<same url>"
```
Test video: Big Buck Bunny 60fps 4K (`aqz-KE-bpKQ`, public, Blender Foundation). Verify with the bundled ffprobe.

**yt-dlp plugin:** `python3 -m pip install --target DIR yt-dlp==<version> yt-dlp-ejs`, then
`python3 Tests/player_cache_test.py DIR` (yt-dlp's real code, no internet) and `python3 Tests/player_cache_speed.py DIR
vendor/bin/qjs dist/Haul.app/Contents/Helpers/haul-js` (YouTube's current player script, no video). Windows CI runs both.
`HAUL_YTDLP_PLUGIN=/nowhere` switches the plugin off for comparisons.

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
| Refusals and drops (0.2.1 / Windows 0.1.3, local server, 4 MB/s per conn, up to 8 conns, median of 5; Windows engine within 0.5 s) | 300 MB, one drop every 3 s: 88 → 13 s (aria2 9 s). 100 MB, about 7 random drops: 28 → 6.5 s. 300 MB, only the first two range requests refused: 76 → 23 s (aria2 13 s). First request answered 429: failed → waits and downloads. Real limit of 4: same speed, 1–2 refused requests more in a long download |
| YouTube with bundled helpers only | lookup ~10 s; 720p60 16 s; 1080p60 19 s (h264 1920×1080 60fps + aac); 4K60 32 s (av1 3840×2160 + aac); MP3 15 s |
| YouTube vs yt-dlp | 4K AV1: Haul 18 s vs yt-dlp 27.9 s; 1080p60: 9.4 s vs 9.1 s (yt-dlp -N 8) |
| 0.2.0 → 0.2.1, in the built apps (2026-12-31, 3 videos) | link opened → qualities, median of 9: 11.2 → 5.8 s; first start (3 runs): 11.9 → 6.6 s; download started → first data (3 runs): 10.9 → 0.05 s; same quality lists |
| Player cache + haul-js, in the built app (2027-01-01, same 3 videos, 0.2.1 without → with) | link opened → qualities: 5.9 s (7 runs) → 2.6 s (9 runs); first start 6.4 → 3.2 s (2 runs each); same quality lists |
| Windows 0.1.3 on GitHub's x64 machine (run 53111854881) | preparing YouTube's player script: 11.7 s → 0.5 s once kept (32-bit 12.7 → 0.9 s). Test page, 0.1.1 → 0.1.3: qualities 2.3 → 1.3 s (cold 7.5 → 3.9 s), first data 2.3 → 0.05 s. Whole YouTube lookups on Windows: not measured (YouTube refuses GitHub's machines). The ARM click-through fails in every run since 0.1.2's (optional job): a `wsl.exe` window of the machine comes in front of Haul |
| Extension | link download caught (byte-identical), video button, web pages refused by bridge |
| Bridge security (curl) | Origin https://evil.example → 403; no Origin → 403; extension Origin → 200 |
| Limits (after 0.1.0, local server 4 MB/s per conn) | `-l 1M` 20 MB: 1.00 MB/s, 3 s windows 0.87–1.12. `-l 10M` 100 MB: ramps to 3 conns, 9.6 MB/s. Unlimited 100 MB unchanged (adaptive 6 s, `--fixed` 3.3 s) |
| Video limit (after 0.1.0) | DASH page (video+audio streams, our engine) `-l 1M`: 0.98 MB/s, windows 0.79–1.17 (0.1.0 ignored it: full speed). HLS (yt-dlp fallback) `-l 1M`: 0.99 MB/s, steady |
| App end to end (test build, local server, measured from `.haul-state`) | Settings and Add dialog render; per-download 1 MB/s → 1.00 MB/s; changed live to 5 MB/s → 5 MB/s within 2 s; None → ~7 MB/s; total 2 MB/s over 3 downloads → 1.91 MB/s, split evenly; adaptive off + cap 4 → server saw exactly 4 connections for 3 downloads (16 MB/s), refilled when one ended; Add dialog 2 conns + 500 KB/s → 0.52 MB/s, saved on the item; DASH video page at 1 MB/s → ~1 MB/s, merged h264 720p + aac. All files byte-identical |
| Total limit / per-server cap (after 0.1.0, scratch harness on HaulCore) | 3 downloads share 3 MB/s ≈3.3 MB/s; raised live to 9 MB/s → 9.8 MB/s at once. Cap 3 + adaptive up to 16: never >3 open. Cap 4 + fixed 8, two downloads: 4+1 (first connection is guaranteed), second grows to 4 when first ends; slots all released |

**Mac parity UI smoke test (2026-12-16, test copy of the app):** old downloads list loads; queues sidebar,
Tasks/Downloads menus; batch download of 12 links; site grabber found 15 files on a local site with robots.txt;
Settings › Network and Queues; Add dialog with queue, keep up to date and ZIP preview — all worked. The queue editor
(Downloads › New Queue…) was checked on screen on 2026-12-31: scrolls, Cancel/Save stay in view, schedule saved.

**Unit tests**: `Tests/HaulCoreTests` (Swift Testing, 187 tests in 26 suites: video lookups and yt-dlp updates with fake
programs and a local server, ConnectionRamp, queues/slots, scheduler,
when done, retry, sync, network/proxy, link logins, FTP, batch, link lists, link detection, HTML links, grabber +
projects, ZIP preview). On a Mac with
only the Command Line Tools run **`Tests/run-tests.sh`** (plain `swift test` doesn't find Testing.framework there; the
"built for newer version 14.0" linker warning is expected); with full Xcode plain `swift test` works. Tests for
Prober/QualityPicker/segment splitting would still be worthwhile.
`Tests/rangeserver.py` throttles smoothly: after a lag it no longer sends a burst to catch up (that made speeds jump
and confused the ramp's measurements).

## 10. Pitfalls already hit (don't repeat)
- Extension `fetch` to `/ping` with GET was refused from the service worker in some cases → use **POST** for ping.
- `chrome.downloads.onDeterminingFilename` did not reliably intercept → use **`onCreated`** + cancel + erase.
- QuickJS: wrong CMake target (`qjs` vs `qjs_exe`); 0.10.x far too slow; official Mac builds require macOS 26.
- `cp haul Contents/MacOS/haul` overwrote `Haul` (case-insensitive FS) → CLI lives in `Contents/Helpers`.
- Some servers (Hetzner's speed test) hang up on CFNetwork's own user agent and on browsers' ones. So Haul calls itself
  `Haul/<version>` everywhere (`NetworkConfig.defaultUserAgent`, Windows `Http.DefaultUserAgent`), and when such a hang-up
  meets the browser's user agent that came with a caught link, the probe asks once more under Haul's name and the
  download keeps it (`RemoteInfo.userAgent`). A user agent the user set is never swapped.
- YouTube sometimes answers a lookup with "Sign in to confirm you're not a bot", more often after many lookups in a short
  time (5 of 40 in a test). Not the plugin: it also happens without it. Don't run dozens of lookups on the owner's line.
- OVH punishes multiple connections per IP — reason for the adaptive ramp. Don't benchmark against it.
- `timeout` command doesn't exist on macOS; zsh doesn't word-split `$var`.
- Driving the Add sheet by synthetic typing dismissed it; use `open "haul://add?url=…"` to test adds.
- The Add sheet auto-probes a link already on the clipboard (sends one request to that site) — by design, but be
  aware when testing.
- In this setup, AI agents may be blocked from running build scripts on downloaded sources or running downloaded
  binaries; ask the owner to run `scripts/build-vendor.sh` and paste the output.
- `SegmentedDownload` and the CLI still produce some Swift 6 concurrency warnings (builds fine in Swift 5 mode).
- Test pages for video limits: `Tests/rangeserver.py` always sends `application/octet-stream`, so yt-dlp's generic
  extractor treats an .html page as a file. Serve a `.mpd` (two `<BaseURL>` representations → two direct http
  streams) or an HLS master `.m3u8` with `RESOLUTION`/`CODECS` instead; a bare `<video src>` page or media
  playlist has no height/codec, so `QualityPicker` finds no options ("no downloadable formats").
- Don't run `.build/release/HaulApp` for quick UI checks on the owner's Mac: it shares
  `~/Library/Application Support/Haul/downloads.json` and the bridge port with the installed app.
  For an app test: quit the installed Haul, back up the prefs (`defaults export app.haul.Haul …`) and
  downloads.json, copy dist/Haul.app to dist/test/ with the new binaries, then restore. `defaults import`
  MERGES — `defaults delete` keys the test added. Plain `open "haul://…"` goes to whichever Haul.app
  LaunchServices registered (it started dist/Haul.app); use `open -a <test app> "haul://add?url=…"`.
- **Isolated test copy** (no backup needed): copy the app, give it its own `CFBundleIdentifier` (own prefs), re-sign it ad
  hoc, and start its binary with `CFFIXED_USER_HOME=<folder>` (own Application Support). The variable alone is not enough:
  prefs go through cfprefsd by bundle id and landed in the owner's real ones.
- Prefs written from outside (`defaults write`) are read by new downloads but don't trigger live changes
  (`UserDefaults.didChangeNotification` is in-process only); the Settings window does.
- **Two platforms, one release list.** GitHub has a single "Latest" for the repo. Haul for Windows up to 0.1.2 reads it and
  takes tags `v1.2.3` as its own, so while a Mac release `v…` is Latest it offers Windows users the Mac's version. Fixed
  after 0.1.2: only `windows-v…` counts, from the whole list. Installed copies stay that way, but they ignore tags starting
  `mac-v`: so Mac releases are tagged **`mac-v<version>`** since 0.2.1 (never `v…` again), and stay the Latest one (MAC-GUIDE links to it).
  Haul for Mac checks for new versions itself since 0.2.2 (`UpdateChecker`, `HaulUpdates`): only finished releases tagged
  exactly `mac-v1.2.3` count, so a wrongly tagged release is never offered. 0.2.1 and older have no check. It only opens the
  release page, as unsigned apps can't safely replace themselves (Sparkle after signing, §11).
- The Settings/Add pickers can't be operated by background computer-use tools (menus); it needs full-screen control.

## 11. What's next (prioritized)
0. **Next**: friend testing of Mac 0.2.2 and Windows 0.1.3 (real YouTube on Windows, Intel Macs), and Firefox add-on signing (item 5).
   Fixed in the code after both (not released yet): one early drop of a new connection no longer counts as a server limit (§5).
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
5. **Firefox**: the extension and the setup window support it (§6.4); left to do is **signing** the add-on on
   addons.mozilla.org (unlisted, owner's account, see FIREFOX.md) and putting the signed .xpi in dist/firefox-signed/.

6. Chrome Web Store (unlisted) to allow IDM-style one-click install via External Extensions JSON — optional;
   owner currently prefers Load unpacked.
7. Smaller: localization, first-download ramp cost (start at 2–4 connections for hosts known to be friendly?).
   Done since 0.1.1: Mac bridge `/links`, site grabber, FTP (and the rest of the Windows parity, §6.2).

## 12. Working with the owner
- Explain in plain language; the owner wants results and short, clear instructions (full copy-paste commands
  that work from their home folder or the repo folder, never `sudo`).
- Ask before outward-facing actions (publishing releases, making the repo public, store submissions).
- Keep the no-DRM / public-videos-only line.
