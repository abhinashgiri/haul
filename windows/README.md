# Haul for Windows

Work in progress. The plan, decisions and milestones are in [PLAN.md](PLAN.md); the Mac app and shared
context are described in [../AGENTS.md](../AGENTS.md).

**Status: M1–M5 and M7 done and green on Windows CI** (engine, video, browser bridge, app, installer, IDM extras).
Not yet tried by a person on a real PC: [TESTING-BY-HAND.md](TESTING-BY-HAND.md). Not released (M6 waits for the owner).

| Path | What it is |
|---|---|
| `src/Haul.Core/` | Engine (port of the Mac `SegmentedDownload`), prober, resume state (same JSON as the Mac), speed limits, per-server connection cap, Windows file-system bits (sparse files, Mark of the Web, safe names) |
| `src/Haul.Core/Media*.cs`, `Tools.cs` | Video pipeline (port of the Mac `Media*.swift`): yt-dlp lookup, quality picker, streams through the engine, ffmpeg join, yt-dlp fallback for HLS; helpers run without a window and die with Haul (job object) |
| `src/Haul.Core/Bridge/` | Browser bridge for the extension (127.0.0.1:17823) and extension setup (browser detection) |
| `src/Haul.Core/App/` | App logic without UI: download queue, settings, scheduler, synchronization ("keep this file up to date", `Sync.cs`), IDM command line (`CommandLine.cs`), retries (`Retry.cs`), custom antivirus arguments (`Antivirus.cs`), update check (`Updates.cs`), passwords kept out of saved links (`LinkCredentials.cs`), links (unit-tested on any OS) |
| `src/Haul.App/` | `Haul.exe`, the WPF app: window, Add dialog, Settings, tray, extension setup. `Extensions.cs` is where batch/grabber/import/export/network/site-login features plug into the Tasks menu and Settings |
| `src/Haul.Cli/` | `haul.exe`, same options as the Mac `haul` |
| `scripts/build-tools.sh` | Builds our own small LGPL ffmpeg/ffprobe (with LAME for MP3) and QuickJS for x64, ARM64 and 32-bit x86, cross-compiled on Linux (GitHub Actions) with pinned, checksummed sources |
| `scripts/fetch-tools.py` | Downloads the bundled helpers (yt-dlp, QuickJS, ffmpeg) into `vendor/win-ARCH/`, refusing any file whose sha256 doesn't match |
| `tests/Haul.Core.Tests/` | xUnit: unit tests + engine tests against `../Tests/rangeserver.py` |
| `tests/cli_e2e.py` | End-to-end test of a published `haul.exe` (crash + resume, limits, errors, non-ASCII names) |
| `tests/media_e2e.py`, `tests/media/` | Video end to end without YouTube: tiny synthetic DASH and HLS pages (quality list, video+audio join, M4A, MP3, crash + resume, speed limit, helpers die with haul.exe) |
| `tests/app_smoke.py` | Starts the real Haul.exe and downloads through its bridge (Windows CI) |
| `tests/extension/` | Playwright: the unchanged extension in Chromium against `haul.exe --bridge` |
| `../.github/workflows/windows.yml` | CI on GitHub's Windows computers |

## Build and test

Needs the .NET 10 SDK and Python 3. Works on Windows, and on a Mac for everything except the Windows-only checks.

```bash
cd windows
dotnet test tests/Haul.Core.Tests                         # 89 tests, ~25 s
dotnet publish src/Haul.Cli -c Release -r win-x64 -o artifacts/win-x64     # or win-arm64, win-x86
python3 -I tests/cli_e2e.py artifacts/win-x64/haul.exe ../Tests/rangeserver.py   # on Windows: python
python3 -I scripts/fetch-tools.py x64                     # helpers into vendor/win-x64 (~200 MB download once)
# or, with the tools-win-ARCH builds from a GitHub run unpacked into built/:  fetch-tools.py --built built x64
python3 -I tests/media_e2e.py artifacts/win-x64/haul.exe ../Tests/rangeserver.py vendor/win-x64
```
On the Mac, `media_e2e.py` without the last argument uses Homebrew's yt-dlp and ffmpeg.

On the dev Mac the SDK comes from Homebrew (`brew install dotnet@10`); set
`DOTNET_ROOT=/opt/homebrew/opt/dotnet@10/libexec` and put `/opt/homebrew/opt/dotnet@10/bin` first on PATH.

Each published `haul.exe` is one self-contained file (~35 MB): nothing else needs installing on the PC.

### In a Windows 11 ARM VM on the Mac (UTM, "Shared Network")

Windows on ARM runs all three builds: ARM64 natively, x64 and 32-bit x86 through Windows' emulation.

```bash
windows/tests/make-vm-bundle.sh ~/haul-vm            # 3 haul.exe + portable .NET SDK/Python for the VM (pinned checksums)
python3 -I windows/tests/vm-host.py ~/haul-vm        # serves them on 192.168.64.1 only; waits for the VM
```
Then in PowerShell inside the VM:
- `iwr http://192.168.64.1:8000/vm-quick.ps1 -UseBasicParsing | iex` — on a clean Windows with nothing installed:
  each haul.exe starts, downloads byte-identical, survives a crash and resumes, 404, non-ASCII names,
  "downloaded from the internet" mark, one real GitHub HTTPS download.
- `iwr http://192.168.64.1:8000/vm-full.ps1 -UseBasicParsing | iex` — the CI job: all engine tests (incl. the 2 GB
  NTFS test) and `cli_e2e.py` for all three builds. Unpacks .NET and Python into `%LOCALAPPDATA%\HaulTest` only.

Both send their log back to the Mac (`~/haul-vm/results/`).

## Using haul.exe

```
haul https://example.com/file.zip                 # up to 8 connections, adaptive
haul -c 16 -d D:\Downloads https://example.com/big.iso
haul -l 2M https://example.com/file.zip           # speed limit
haul --info https://example.com/file.zip          # size, resumable?, name
haul --list https://www.youtube.com/watch?v=…     # qualities on a video page
haul -f 1080 https://www.youtube.com/watch?v=…    # or 720p60, 4k, best, audio (M4A), mp3
```
haul.exe looks for helpers in `%LOCALAPPDATA%\Haul\bin`, then the `tools` folder next to it, then PATH
(`HAUL_TOOLS_DIR` overrides; `HAUL_BUNDLED_ONLY=1` skips PATH). `haul --check-helpers` shows whether each can run.
yt-dlp is a folder (`yt-dlp\yt-dlp.exe` + `_internal`): the newest of `tools\yt-dlp` and the daily updates in
`%LOCALAPPDATA%\Haul\bin\ytdlp\VERSION` is used (`YtdlpInstall.cs`, `YtdlpUpdater.cs`).
Ctrl+C pauses; run the same command again to resume.
