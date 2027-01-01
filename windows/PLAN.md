# Haul for Windows — plan

Status (2026-12-15): **M1–M5 and M7 built; every Windows check on GitHub passes** (run 49549453556: 441 unit tests,
`haul.exe` and video tests on x64/x86/ARM64, Chromium + Firefox extension tests, install/upgrade/uninstall on x64 and
ARM64 plus the 32-bit build). Not yet tried by a person on a real PC: see [TESTING-BY-HAND.md](TESTING-BY-HAND.md).
Not released (M6 waits for the owner). See [README.md](README.md).
Read with `../AGENTS.md` (Mac app: §5 engine, §6 video/bridge/extension, §11 item 2).

## In plain words

- Haul for Windows will be a **separate Windows app written in C#** that works the same way as the Mac app:
  the same fast multi-connection engine, the same YouTube pipeline (yt-dlp + ffmpeg + QuickJS, all bundled),
  and the **same browser extension, unchanged** — it talks to Haul on the same local address.
- Friends get **one file, `Haul-Setup-0.1.0.exe`, that works on any Windows 10 or 11 PC** — ordinary Intel/AMD
  64-bit PCs, ARM laptops (Surface, Snapdragon) and old 32-bit PCs. The installer picks the right version by itself,
  like the Mac's universal DMG. Double-click, Next, Finish. No admin password, and **nothing else to install**:
  .NET, yt-dlp, ffmpeg and QuickJS are all inside. Until the app is signed, Windows shows a blue "Windows protected your PC" box once; they click
  **More info › Run anyway** (the Windows version of the Mac "Open Anyway" step).
- This Mac cannot run Windows programs, so every build and test runs on **GitHub's Windows computers**
  (GitHub Actions) on each change, plus a **Windows 11 virtual machine on the Mac** (UTM) for checking by eye.
- Same rules as the Mac app: **public videos only, no DRM circumvention, ever.**

## Decisions for the owner (my recommendation first)

| # | Question | Recommendation | Alternative |
|---|---|---|---|
| 1 | UI toolkit | **WPF on .NET 10 (LTS, supported to Nov 2028)** with the built-in Windows 11 "Fluent" look. Mature, easy to test from CI, no extra runtime, runs on Windows 10 and 11. | WinUI 3 (Windows App SDK 2.x): slightly more "native Windows 11", but heavier, younger, more packaging pitfalls when developed blind from a Mac. |
| 2 | Installer | **Inno Setup 7**, per-user install (no admin), unsigned at first. | MSIX: cleaner, but **cannot be installed at all without a trusted signature** — a non-starter until we pay for signing. |
| 3 | Signing | **Unsigned for v0.1** (same as the Mac DMG); revisit when friends complain. | Azure Artifact Signing (formerly Trusted Signing) ≈ $10/month — check identity-validation eligibility for the owner's country first. |
| 4 | Which PCs | **Decided by owner (2026-12-10): any Windows PC, one complete package, no other installs.** One installer holding three builds — x64, ARM64 and 32-bit x86 — and installing the matching one (see "Supported PCs"). | — |
| 5 | Extension wording | Change "on your Mac" → "on your computer" in `manifest.json`/`background.js` (text only, protocol untouched; shared with the Mac app, so I'll ask before touching it). | Ship a Windows copy with different text (two copies to keep in sync — not recommended). |
| 6 | Next step | **Approved by owner (2026-12-11): build the Windows version**, starting with M1. | — |

Cost note: the repo is private, so GitHub Actions minutes count against the account's monthly allowance, and
Windows minutes count double. One full test run should take ~5–10 minutes; check the billing page if in doubt.

## Supported PCs (owner's requirement: any Windows machine, one complete package)

| PC | Build installed | Helpers inside it |
|---|---|---|
| Windows 10/11, 64-bit Intel/AMD (almost all PCs) | x64 | `yt-dlp.exe`, `qjs-windows-x86_64.exe`, our ffmpeg x64 |
| Windows 11 on ARM (Surface Pro X/11, Snapdragon laptops) | ARM64 (native, full speed) | `yt-dlp_arm64.exe`, QuickJS built by us for ARM64 (no official one), our ffmpeg ARM64 |
| Windows 10, 32-bit (old PCs); also the fallback for Windows 10 on ARM | x86 | `yt-dlp_x86.exe`, `qjs-windows-x86.exe`, our ffmpeg x86 |

- Everything is self-contained: the .NET runtime is bundled per build; ffmpeg/QuickJS are built statically, and CI
  checks every `.exe` and `.dll` imports only DLLs that ship with Windows itself (no "VC++ Redistributable" needed).
- Limit: **Windows 7 and 8.1 can't be supported** — current .NET and yt-dlp no longer run there.
- Playing the files: H.264 MP4 (the default up to 1080p) plays in Windows' own player on every PC. 1440p/4K files use
  AV1/VP9, which Windows' player plays only with Microsoft's free video extensions (preinstalled on most Windows 11
  PCs). Haul still downloads them without anything extra; the Add dialog will say "best played in VLC" when the
  extension is missing.
- Cost of covering everything: the installer is bigger (three builds; estimate 150–250 MB, measured in M5). If that
  turns out too big, the 32-bit build is the one to drop (very old PCs only).

## IDM feature checklist (owner: "each and everything similar to IDM")

Goal: everything IDM does for downloading, in Haul's own design and name (we copy features, not IDM's look or
branding). "Mac" = already in Haul 0.1.0 for Mac; "M#" = Windows milestone that delivers it (§9).

| IDM feature | Mac | Windows |
|---|---|---|
| Multi-connection download with dynamic segmentation, no slow tail | ✓ | M1 |
| Resume after pause, crash, reboot; refresh an expired link and keep going | ✓ (resumeKey) | M1; "Refresh download address" button M4 |
| Per-connection progress bar and connection details | ✓ | M4 |
| Max connections per server; adaptive count for servers that punish many connections | ✓ | M1 |
| Speed limiter: total for all downloads and per download, also for video downloads | per download, files only (video ignores it) | M1 engine, M4 UI (all) |
| Connection settings: max per download, max per server, per-download override in the Add dialog, adaptive on/off | max per download ✓, adaptive always on | M1 engine, M4 UI (all) |
| Catches downloads from Chrome, Edge, Brave, Opera, Vivaldi | ✓ | M3 |
| Catches downloads from **Firefox** | — | M7 (needs Mozilla signing of the extension — ask owner first) |
| Skip-catching rules: min size, file types, site exceptions; hold a key to let the browser download | size/types ✓ | M3 (+ site list, + Alt-click bypass) |
| "Download this video" button over videos, and video pages on ~1,000 sites | ✓ | M2/M3 |
| Quality choice (720p…4K/8K), audio-only, MP3 | ✓ | M2 |
| HLS/stream capture fallback | ✓ (via yt-dlp) | M2 |
| Playlists | ✓ | M2 |
| Context menu "Download with Haul" (link, media, page) | ✓ | M3 |
| Clipboard watcher; `haul://` links; drag a link onto Haul or a small **drop target** window | clipboard ✓ | M4 (all three) |
| Queues: start/stop, max simultaneous, order/priority, several named queues | one queue ✓ | M4 (named queues + priority) |
| Scheduler: start at a time, stop at a time, days of week | start ✓ | M4 (start/stop/days) |
| When done: nothing / sleep / hibernate / shut down / close Haul | sleep ✓ | M4 |
| Categories with own folders (Video, Music, Programs, Documents, Compressed) | ✓ | M4 |
| "Download complete" box: Open, Open folder, Close; sound | notification ✓ | M4 |
| Virus scan after download | Gatekeeper flag ✓ | M1 Mark of the Web; M4 ask Windows' own antivirus (Defender) to scan the finished file (`IAttachmentExecute`) |
| Batch download (`file001…file100.zip` patterns, list of links, import/export list) | — | M7 |
| Site grabber (download all images/files from a site, with filters and depth) | — | M7 |
| Site logins (user/password per site), cookies from the browser | cookies ✓ | M3 cookies; M7 logins (kept in Windows Credential Manager) |
| Proxy: system proxy, manual HTTP/SOCKS | system ✓ | M1 system; M7 manual |
| FTP downloads | — | M7 |
| Periodic sync of a file ("synchronization queue": re-download when it changes) | — | M7 ✓ built: "Keep this file up to date" (per file or Settings interval/schedule), ETag → Last-Modified → size check, atomic replace (+ optional backup). Servers sending none of the three can't be checked (no full-file compare, by design) |
| Start with Windows, tray icon with live speed | menu bar ✓ | M4 |
| Command line | ✓ | M1 (`haul` CLI); M7 ✓ IDM-style `Haul.exe /d URL [/p folder] [/f name] [/a] [/n] [/q] [/s]` (`/h` accepted, ignored), also forwarded to a running Haul |
| Automatic retry of failed downloads | engine retries ✓ | M7 ✓ per queue (default 5 tries, 30 s apart), only for errors that may pass (network, timeouts, 408/429/5xx; not 404/410, full disk, login failed); "Retrying in 25 s (2/5)" |
| When done per queue, incl. "Run a program" | — | M7 ✓ (not when the queue is stopped by hand; main queue keeps the old global setting as default) |
| Download quota (at most N MB per M minutes) | — | M7 ✓ pauses with "Quota reached, resumes at 14:32", continues by itself |
| Custom antivirus program after download | — | M7 ✓ path + arguments with `[File]`, run hidden, "Antivirus reported a problem" on nonzero exit; Windows' own check when empty |
| "Download complete" box: Open with…, drag the file out (also from list rows) | — | M7 ✓ |
| Categories by site; recent folders; last folder per category | — | M7 ✓ (sites checked before file types; 10 recent folders in the Add dialog) |
| Show/hide list columns (right-click a column header) | — | M7 ✓ saved |
| Check for a new Haul | — | M7 ✓ weekly + "Check now" (GitHub releases, only `windows-v*`: `v*` is the Mac; never installs) |
| Scheduled site-grabber projects | — | M7 ✓ (Tasks › Grabber projects; checked once a minute) |
| ZIP contents preview before downloading | — | M7 ✓ "Preview contents…" in the Add dialog and the list context menu for .zip links (files, sizes, dates, folders, password-protected marker) |
| "Download all links" from the browser page | — | M7 ✓ pick list (each link gets only its own site's cookies) |
| Light/dark theme, follows Windows | ✓ | M4 |

After the Windows version reaches this list, the M7 items should be added to the Mac app too, so both stay equal.

## 1. Project layout (everything new lives under `windows/`)

```
windows/
  PLAN.md                     this file
  Haul.slnx                   solution
  src/Haul.Core/              net10.0, no UI and no Windows-only APIs where avoidable: engine, prober, models,
                              media (yt-dlp models, QualityPicker, pipeline), tools runner, formatting
  src/Haul.Cli/               haul.exe — same flags as the Mac CLI (-c, -o, -d, -l, -H, -q, --info, --fixed,
                              -f/--quality, --list, --video); the main test driver
  src/Haul.App/               net10.0-windows WPF app (main window, add dialog, settings, tray, setup window, bridge)
  tests/Haul.Core.Tests/      xUnit: unit tests + engine integration tests against ../Tests/rangeserver.py (reused as is)
  tests/extension/            Windows runner for the existing Playwright test (test.mjs reused)
  installer/Haul.iss          Inno Setup script
  scripts/fetch-tools.ps1     downloads pinned helpers, verifies sha256, fills vendor/win-x64/
```
The only file outside `windows/`: `.github/workflows/windows.yml` (GitHub only reads workflows from there),
filtered to `windows/**`, `BrowserExtension/**` and `Tests/rangeserver.py` so Mac-only changes don't use minutes.
The Mac app (`Sources/`, `scripts/`, `Resources/`) is not touched.

## 2. Engine port (`Haul.Core`, mirrors `SegmentedDownload.swift`)

- **Probe**: `GET` + `Range: bytes=0-0` + `Accept-Encoding: identity`; 206/200/416 handled exactly as on Mac;
  file name from Content-Disposition, else the last URL path segment.
- **One connection per worker**: each worker owns its own `HttpClient(new SocketsHttpHandler { MaxConnectionsPerServer = 1,
  AutomaticDecompression = None, AllowAutoRedirect = true })`, HTTP/1.1, `HttpCompletionOption.ResponseHeadersRead`.
  System proxy is used by default (like URLSession).
- **Dynamic re-splitting**: a finished worker takes the upper half of the largest remaining segment; min segment 512 KB.
- **Writes**: `File.OpenHandle` + `RandomAccess.Write(handle, bytes, offset)` into a pre-sized `<name>.haul`; no merge step.
  - **Windows pitfall**: on NTFS, writing far past the file's "valid data length" makes Windows zero-fill the gap
    first (a 4 GB file can stall for seconds when worker 8 writes near the end). Fix: mark the partial file
    **sparse** (`FSCTL_SET_SPARSE`) before sizing it; test with a 4 GB file. FAT32/exFAT drives: no sparse; FAT32
    also can't hold files ≥ 4 GB → check and give a clear error up front.
- **Resume**: `<name>.haul-state` JSON, saved every second, **same schema as the Mac** (`version, url, key, size, etag,
  lastModified, segments[{start,end,received}]`). `If-Range` with a strong ETag or Last-Modified; `resumeKey` for
  expiring signed URLs.
- **Adaptive connections** (default on): start at 1 (or the per-host number remembered in settings), double while each
  doubling gives ≥ 15 % more speed, else revert and hold 10 s (doubling to 120 s); on server errors retire a worker
  and lower the ceiling; never fail while one connection still works.
- **Speed limit**: token bucket (burst = rate/4) applied in the read loop (no task suspend on .NET).
- `maxRequestSize` (YouTube ~10 MB chunks), retries with backoff (8), 30 s timeout, default up to 8 connections.
- **Finishing**: rename `.haul` → final name with a short retry loop (antivirus often holds a fresh file for a moment);
  then add the **Mark of the Web** (`Zone.Identifier` stream with `ZoneId=3`, `ReferrerUrl`, `HostUrl`), the Windows
  equivalent of the Mac quarantine flag, so Windows still warns about downloaded programs.
- **File names**: strip `<>:"/\|?*` and control characters, avoid reserved names (`CON`, `NUL`, `COM1`…), trailing dots/
  spaces; app manifest declares `longPathAware` for paths over 260 characters.

## 3. Video pipeline (mirrors `Media*.swift`)

Same steps: `yt-dlp --dump-json --no-playlist` → QualityPicker → our engine downloads video+audio streams in parallel →
`ffmpeg -c copy -movflags +faststart` joins them; MP3 via LAME; HLS/odd sites fall back to yt-dlp itself.
Windows specifics:
- Helpers run with no console window; cancelling kills the whole process tree (a Job Object makes sure helpers die
  with Haul). Read yt-dlp output as UTF-8 (`PYTHONIOENCODING=utf-8`) so non-English titles survive.
- Codec choice: **H.264 + AAC up to 1080p** (plays in the built-in Windows Media Player everywhere). Above 1080p,
  **AV1 if the PC has a hardware AV1 decoder** (checked with Media Foundation `MFTEnumEx`, hardware flag), else VP9.
  Note for friends: AV1/VP9 playback in Media Player needs Microsoft's free "AV1 / VP9 Video Extensions" (usually
  preinstalled on Windows 11); VLC plays everything.
- Helpers are copied on first launch to `%LOCALAPPDATA%\Haul\bin` so yt-dlp can update itself daily (`-U`, stable).

- **Player cache** (after 0.1.2): yt-dlp gets Haul's plugin `YtDlpPlugin` (next to Haul.exe, `--plugin-dirs`), which keeps
  YouTube's prepared player script in `%LOCALAPPDATA%\Haul\player-cache`; lookups after the first skip that step. How it
  works and its safety rules: AGENTS.md §6.1. CI runs its tests and measures the step with the bundled QuickJS.
- **User agent** (after 0.1.2): `Haul/<version>`; a server that hangs up on the browser's name from a caught link is asked
  once more under Haul's own (`Http.TryUnderOwnName`, `RemoteInfo.UserAgent`).

**Bundled helpers (checked 2026-12-10; GitHub's sha256 for each file):**

| Helper | Version | File | sha256 | Notes |
|---|---|---|---|---|
| yt-dlp | 2026.12.12 | `yt-dlp_win.zip` (24.0 MB), unpacked into `tools\yt-dlp` | `838224680e56894d2873fad6441c29a6f52641d96f7ecfd03dd3c799be53a9d7` | Unpacked since 2026-12-31: the one-file `yt-dlp.exe` unpacks itself on every start (1–1.6 s slower). ARM64 and x86 hashes: `scripts/fetch-tools.py`. Windows 10+. |
| QuickJS-ng | 0.18.0 (same as Mac) | `qjs-windows-x86_64.exe` (1.9 MB) | `ff03398d74ea6e6bd3a8e58058f7003225abcac229d7d57775b7aaae812a49c7` | No Windows ARM64 build exists (x64 runs emulated). First CI job checks its DLL imports (`dumpbin /dependents`) and that yt-dlp accepts it (`--js-runtimes quickjs:<path>`) and stays ~10 s per lookup. |
| ffmpeg + ffprobe | **8.0, built by us** (same minimal LGPL config as Mac + LAME 3.100), cross-compiled with MinGW in CI | — | recorded when built | Matches the Mac build and stays small (a few MB). Ready-made LGPL builds are 170 MB zips with far more than we need. |
| ffmpeg (prototype only) | BtbN pinned `autobuild-2026-12-09-12-43`, n8.1.4 | `ffmpeg-n8.1.4-6-gb017be31ff-win64-lgpl-8.1.zip` (171 MB) | `4969ec834ae09d175e339f8fa08c8a22ef789016a949c05dfaee7182d4d286e7` | Only to unblock M2 testing. Never use BtbN's `latest` tag: its files change daily, so checksums can't be pinned. |

`fetch-tools.ps1` refuses any file whose sha256 doesn't match. Licences: ffmpeg/LAME LGPL as separate executables
(no `--enable-gpl/--enable-nonfree`), yt-dlp Unlicense, QuickJS MIT; the installer ships their licence texts.
Known risk: some antivirus products occasionally flag `yt-dlp.exe` (PyInstaller) as suspicious — test with Defender.

## 4. Browser bridge — protocol identical, extension unchanged

- Listen on **127.0.0.1:17823** only, with a small hand-written HTTP server on `TcpListener` (like the Mac's
  `NWListener` one). Not `HttpListener`: binding it to `127.0.0.1` needs an admin URL reservation. Loopback-only
  listening doesn't trigger a Windows Firewall prompt.
- Same rules: only `chrome-extension://`, `moz-extension://`, `safari-web-extension://` Origins (web pages → 403);
  `OPTIONS` with CORS + `Access-Control-Allow-Private-Network`; `GET|POST /ping` → `{"app":"Haul","version":"…"}`;
  `POST /add {url, filename?, referrer?, cookies?, userAgent?, pageTitle?, direct?}`.
- Single instance: a second launch (or a `haul://add?url=…` link, registered under HKCU) hands its URL to the running
  Haul over a named pipe and exits.
- **Setup window**: keep the extension at `%LOCALAPPDATA%\Haul\Browser Extension` (refreshed on every launch); detect
  **Edge** (the Windows default — must be first-class), Chrome, Brave, Opera, Vivaldi; "Open in <browser>" starts that
  browser at its extensions page, opens the folder in Explorer and copies its path. Green status when the extension pings.

## 5. App (`Haul.App`, WPF)

Same features as the Mac app: queue (All/Active/Completed/Unfinished/categories), rows with the per-connection
segment bar, Add dialog with quality picker and playlists, Settings (General/Video/Browser/Schedule), **tray icon**
with live total speed (Windows' menu-bar equivalent), clipboard watcher, scheduler, notifications.
Windows equivalents: data in `%LOCALAPPDATA%\Haul\` (`downloads.json`, `settings.json`), default folder = the user's
Downloads known folder, keep-awake with `SetThreadExecutionState`, optional sleep/shutdown when done, optional
start-at-login (HKCU Run). Test hooks like the Mac's `HAUL_BUNDLED_ONLY=1`, plus `HAUL_DATA_DIR` so tests never touch
real settings.

## 6. Installer and SmartScreen

- Inno Setup, `PrivilegesRequired=lowest`: installs to `%LOCALAPPDATA%\Programs\Haul`, Start-menu shortcut, `haul://`
  handler, uninstaller in Settings › Apps. .NET is **bundled (self-contained)** so friends install nothing else.
  One installer for all three builds: Inno Setup checks the PC (`IsArm64`, `Is64BitInstallMode`) and installs only the
  matching one. Expected size 150–250 MB (to be measured).
- Unsigned: SmartScreen shows "Windows protected your PC" → **More info › Run anyway** (once per version; it fades as
  more people download the same file). Read-me with screenshots goes next to the installer.
- Risk: PCs with **Smart App Control** turned on (only some clean Windows 11 installs) block unsigned apps with no
  override. If a friend hits this, signing becomes necessary (decision 3).

## 7. Testing end to end

| Level | Where | What |
|---|---|---|
| Unit | CI `windows-latest`, every push | segment splitting, re-split choice, QualityPicker on saved yt-dlp JSON, file-name cleanup, state JSON round-trip (incl. a Mac-written file) |
| Engine | CI | `Tests/rangeserver.py` (Python is preinstalled on runners) + `haul.exe`, repeating the Mac matrix: 100 MB at 4 MB/s per connection (1/8/16 conns), `--drop`, `--no-ranges`, odd size, empty file, 404, duplicate names, kill `haul.exe` mid-download then resume (checksum), file changed on server (If-Range), `--reject-over 4`, `--slow-over 1`, speed limit, 4 GB sparse file |
| Media | CI with a local test page (yt-dlp generic extractor + bundled ffmpeg) every push; **YouTube only on demand** | YouTube often blocks cloud computers ("confirm you're not a bot"), so real YouTube checks (Big Buck Bunny `aqz-KE-bpKQ`: list, 720p, 1080p60, 4K, MP3, verified with ffprobe, bundled helpers only) run in the VM on the home connection |
| Bridge + extension | CI | Origin checks (curl), then the existing Playwright test (`test.mjs`) with Chromium + Haul running in test mode: link download byte-identical, video button, web pages refused |
| Installer | CI | silent install (`/VERYSILENT`), launch, `/ping`, one download, uninstall, check nothing is left behind |
| By eye | **Windows 11 ARM VM in UTM** on this Mac (free evaluation/unactivated is fine for testing; x64 apps run emulated) | SmartScreen flow from a browser-downloaded installer, UI, Edge + Chrome "Load unpacked", tray, YouTube on the home line. Ideally one real x64 PC of a friend before sharing widely. |

## 8. What is not changing

Mac app code, the extension's protocol and behaviour, the no-DRM/public-videos-only rule, and "ask before publishing"
(no Windows release, no making anything public, without the owner's OK).

## 9. Milestones

- **M0** — this plan agreed (2026-12-11). ✓
- **M1 — engine prototype** ✓ (built 2026-12-11; green on Windows CI): the download engine only (no window, no video, no installer yet):
  `Haul.Core` engine + prober + resume state, a `haul.exe` command-line tool, unit + engine tests (§7 "Unit" and
  "Engine" rows). Built self-contained for x64, ARM64 and x86 from the start, so "no other install" is proven early.
  Tests run on GitHub's `windows-latest` (x64, and the x86 build on the same machine); ARM64 runs on GitHub's
  `windows-11-arm` runner if the private repo may use it, otherwise in the UTM VM (which is itself Windows on ARM).
  Done = a CI run link with all engine tests passing, and `haul.exe` downloading correctly on a clean Windows with
  nothing installed.
- **M2** — media pipeline + `fetch-tools` (pinned checksums) + our own minimal ffmpeg build in CI.
  Part 1 built 2026-12-11: pipeline port, `haul.exe -f/--list/--video`, `scripts/fetch-tools.py` (Python rather than
  PowerShell so it also runs on the Mac), unit tests on a saved Big Buck Bunny yt-dlp answer, `tests/media_e2e.py`
  on synthetic DASH/HLS pages; CI uses the pinned BtbN ffmpeg for now (x86 package temporarily gets the x64 one).
  Part 2 built 2026-12-15: `scripts/build-tools.sh` cross-compiles ffmpeg 8.0.4 + LAME 3.100 (same minimal LGPL
  set as the Mac) and QuickJS 0.18.0 with llvm-mingw 20261202 (UCRT, so nothing extra on Windows 10/11) for x64,
  ARM64 and x86 on GitHub's Linux machines (~4 MB per architecture instead of BtbN's 120–170 MB). It checks every
  download's sha256, that the programs only use Windows' own DLLs, and the CPU type. CI tests use these builds;
  `fetch-tools.py --built` takes them (ARM64 also gets a native qjs). The BtbN pins stay only for local dev.
- **M3** — bridge + setup window logic; Playwright extension test green in CI.
  Done 2026-12-15: `Haul.Core/Bridge` (TcpListener on 127.0.0.1:17823, no admin rights), browser detection,
  `haul.exe --bridge`; the unchanged extension catches downloads in Chromium on Windows CI, web pages refused.
- **M4** — WPF app (window, add dialog, settings, tray, notifications).
  Built 2026-12-15: `Haul.Core/App` (queue with named queues/priority, settings, scheduler with days, when-done,
  skip rules, categories, links; unit-tested on the Mac) and `src/Haul.App` (WPF). CI's `tests/app_smoke.py`
  starts the real Haul.exe on x64/x86/ARM64 and downloads through its bridge. Not yet clicked through by a person.
  Known gaps: playlist grouping in the list; moving the Main queue vs named queues in the toolbar.
  M7 (integrator, built on the Mac, compiles; not clicked through on Windows yet): playlists grouped and collapsible with
  "Pause/Resume group"; Start/Stop queue act on the selected queue or let you pick one; queues with their own "downloads
  at a time" have their own slots; sortable columns, remembered column widths and window size, Enter/Ctrl+A/Alt+Enter/
  Shift+Del; tray "Speed limiter" on/off + presets; Download-complete box "don't show again"; sounds per event; optional
  temporary folder; Redownload; Properties (address, referrer, resume support, unfinished data, description, sync);
  file-exists box (overwrite / new name / skip); exit confirmation; "Start waiting downloads when Haul starts";
  Tasks menu and Settings tabs for batch/import/export/grabber/network/site logins (`src/Haul.App/Extensions.cs`).
- **M5** — installer + install test in CI. ✓ Built 2026-12-15: one `Haul-Setup-0.1.0.exe` (~205 MB) installs the x64,
  ARM64 or x86 build per PC, per-user (no admin), Start menu, haul:// links, licence notices; CI installs it silently,
  uses it, upgrades over a running copy and uninstalls (helper copies, start-with-Windows entry and, with
  `/REMOVEUSERDATA`, settings removed). The manual pass on a real PC is [TESTING-BY-HAND.md](TESTING-BY-HAND.md).
- **M6** — Haul for Windows 0.1.0: installer attached to a GitHub Release **only after the owner says so**; add a
  Windows section to `AGENTS.md`.
- **M7** ✓ (2026-12-15) — the remaining IDM features from the checklist: Firefox, batch/pattern downloads, site grabber,
  site logins, manual proxy, FTP, sync queue, plus the gaps an IDM audit found (see the checklist above), all tested in
  CI. Firefox still needs signing with the owner's free Mozilla account (`BrowserExtension/FIREFOX.md`).
