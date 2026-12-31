# Haul — a fast download manager for macOS

Multi-connection, resumable downloads; YouTube and ~1,000 other video sites up to 4K/8K;
a Chrome/Edge/Brave/Arc extension that catches downloads; menu bar, queue, scheduler.

## Layout

| Path | What it is |
|---|---|
| `Sources/HaulCore/SegmentedDownload.swift` | The engine: parallel ranges on separate connections, dynamic re-splitting, adaptive connection count, resume, speed limit |
| `Sources/HaulCore/Prober.swift` | Asks a server for size, range support, validators and file name |
| `Sources/HaulCore/Media*.swift` | yt-dlp integration, quality picker, video+audio download and ffmpeg join |
| `Sources/HaulCore/Tools.swift` | Finds and runs the helpers (yt-dlp, ffmpeg, QuickJS) |
| `Sources/haul/main.swift` | Command-line tool (`haul <url>`, `haul -f 1080 <youtube link>`) |
| `Sources/HaulApp/` | The SwiftUI app: window, add sheet, settings, menu bar, browser bridge, clipboard watcher |
| `BrowserExtension/` | Manifest V3 extension for Chromium browsers |
| `Tests/rangeserver.py` | Test server: per-connection throttling, dropped connections, no ranges, connection limits |
| `scripts/` | `build-app.sh`, `build-vendor.sh` (bundled helpers), `make-dmg.sh`, `make-icon.swift` |

## Build

```bash
swift build -c release                      # engine, CLI and app
scripts/build-vendor.sh <sources-folder>    # universal ffmpeg/ffprobe, QuickJS into vendor/bin, yt-dlp into vendor/yt-dlp
scripts/build-app.sh --universal --bundle-tools
scripts/make-dmg.sh                         # dist/Haul-<version>.dmg
```

Without `--bundle-tools` the app uses Homebrew's `yt-dlp`, `ffmpeg` and `deno` if installed.

## Test results (M4 Max, ~400 Mbit/s line)

| Test | Result |
|---|---|
| 100 MB, server limiting each connection to 4 MB/s | 1 conn 26 s · 8 conns 3.3 s (aria2 3.8 s) · 16 conns 1.7 s (aria2 1.9 s) |
| Blender 321 MB from its CDN | Haul 6.2 s = curl 6.2 s = aria2 6.4 s (line speed); checksum matches Blender's |
| YouTube 4K AV1 (712 MB) | Haul 18.0 s vs yt-dlp 27.9 s |
| YouTube 1080p60 | Haul 9.4 s vs yt-dlp `-N 8` 9.1 s |
| Flaky server, no-range server, empty / odd-size files, 404 | correct files, correct errors |
| Pause (Ctrl-C) and crash (`kill -9`) mid-download, then resume | resumes, checksum correct |
| Server punishing >1 connection / rejecting >4 | adapts: 15 s (best 13 s) / 8 s (best 6.5 s) |
| Extension: link click, video button, security (web pages refused) | all pass |
| Bundled helpers only (`HAUL_BUNDLED_ONLY=1`, no Homebrew): lookup / 720p / 1080p60 / 4K / MP3 | ~10 s / 16 s / 19 s / 32 s / 15 s, verified with ffprobe |

Bundled helpers: yt-dlp 2026.12.12 (official, unpacked), QuickJS 0.18.0 and ffmpeg 8.0 + LAME 3.100
(built by `scripts/build-vendor.sh`), all universal and running on macOS 13 or newer.

## Not done yet

- Signing and notarization (needs an Apple Developer ID); until then friends use
  System Settings › Privacy & Security › Open Anyway once.
- Safari extension (needs full Xcode), Firefox packaging, site grabber, FTP.
