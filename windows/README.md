# Haul for Windows

Work in progress. The plan, decisions and milestones are in [PLAN.md](PLAN.md); the Mac app and shared
context are described in [../AGENTS.md](../AGENTS.md).

**Status: M1 (download engine + `haul.exe`) built and tested.** No window, video downloads or installer yet.

| Path | What it is |
|---|---|
| `src/Haul.Core/` | Engine (port of the Mac `SegmentedDownload`), prober, resume state (same JSON as the Mac), speed limits, per-server connection cap, Windows file-system bits (sparse files, Mark of the Web, safe names) |
| `src/Haul.Cli/` | `haul.exe`, same options as the Mac `haul` |
| `tests/Haul.Core.Tests/` | xUnit: unit tests + engine tests against `../Tests/rangeserver.py` |
| `tests/cli_e2e.py` | End-to-end test of a published `haul.exe` (crash + resume, limits, errors, non-ASCII names) |
| `../.github/workflows/windows.yml` | CI on GitHub's Windows computers |

## Build and test

Needs the .NET 10 SDK and Python 3. Works on Windows, and on a Mac for everything except the Windows-only checks.

```bash
cd windows
dotnet test tests/Haul.Core.Tests                         # 63 tests, ~25 s
dotnet publish src/Haul.Cli -c Release -r win-x64 -o artifacts/win-x64     # or win-arm64, win-x86
python3 -I tests/cli_e2e.py artifacts/win-x64/haul.exe ../Tests/rangeserver.py   # on Windows: python
```

On the dev Mac the SDK comes from Homebrew (`brew install dotnet@10`); set
`DOTNET_ROOT=/opt/homebrew/opt/dotnet@10/libexec` and put `/opt/homebrew/opt/dotnet@10/bin` first on PATH.

Each published `haul.exe` is one self-contained file (~35 MB): nothing else needs installing on the PC.

## Using haul.exe

```
haul https://example.com/file.zip                 # up to 8 connections, adaptive
haul -c 16 -d D:\Downloads https://example.com/big.iso
haul -l 2M https://example.com/file.zip           # speed limit
haul --info https://example.com/file.zip          # size, resumable?, name
```
Ctrl+C pauses; run the same command again to resume.
