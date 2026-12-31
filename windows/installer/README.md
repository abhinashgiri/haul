# Haul installer (Windows)

`Haul.iss` (Inno Setup 6.3+ or 7) makes **one** `Haul-Setup-<version>.exe` for every Windows 10/11 PC. It holds
three complete builds and installs only the one the PC needs:

| PC | Build installed |
|---|---|
| 64-bit Intel/AMD | x64 |
| Windows 11 on ARM (Snapdragon, Surface) | ARM64 |
| 32-bit Windows, and Windows 10 on ARM | x86 (32-bit) |

How: 64-bit install mode is on only for `x64compatible` PCs (x64 and Windows 11 on ARM). In 64-bit mode an ARM64
PC (`IsArm64`) gets ARM64, any other gets x64; in 32-bit mode (32-bit Windows, Windows 10 on ARM) it gets x86.
So x64 files never go on an ARM PC. Each build is its own solid block, so setup only unpacks what it installs.

Per user, no admin password, nothing else to install. Installs to `%LOCALAPPDATA%\Programs\Haul`:

```
Haul.exe            the app
haul-cli.exe        the command-line tool (haul.exe would clash with Haul.exe: Windows ignores letter case)
tools\              yt-dlp\ (yt-dlp.exe + _internal), qjs.exe, ffmpeg.exe, ffprobe.exe, their licences, BUILDINFO.txt
BrowserExtension\   the browser extension (Haul copies it to %LOCALAPPDATA%\Haul\Browser Extension)
LICENSES.txt        third-party notices
```
Start menu shortcut, optional desktop icon, `haul://` links, "Start Haul" at the end. A running Haul is closed
for an upgrade. Uninstall (Settings > Apps) removes the program, `haul://`, the "start with Windows" entry and
`%LOCALAPPDATA%\Haul\bin`; it asks whether to remove settings and download list too (default: keep them).
Silent: `unins000.exe /VERYSILENT /REMOVEUSERDATA` removes them.

## Build (on Windows, from `windows\`)

```powershell
foreach ($rid in "win-x64", "win-arm64", "win-x86") {
  dotnet publish src/Haul.App -c Release -r $rid -o app/$rid
  dotnet publish src/Haul.Cli -c Release -r $rid -o artifacts/$rid
}
python -I scripts/fetch-tools.py --built built x64 arm64 x86     # built\ = the tools-win-* CI artifacts
& "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe" /DVersion=0.1.0 installer\Haul.iss   # -> dist\Haul-Setup-0.1.0.exe
```
CI (`.github/workflows/windows.yml`, jobs `installer` and `installer-test`) does exactly this, then installs,
uses, upgrades and uninstalls it on x64 and ARM64 Windows with `tests/installer_smoke.py` (and the 32-bit build
on x64, forced with the test switch `/HAULARCH=x86`).

The installer is unsigned: Windows shows "Windows protected your PC" once; click **More info > Run anyway**.
