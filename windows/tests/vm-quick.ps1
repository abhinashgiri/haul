# Quick test of haul.exe on a clean Windows PC (or VM), with NOTHING else installed.
#
# Run in PowerShell inside the Windows VM (the Mac runs windows/tests/vm-host.py):
#   iwr http://192.168.64.1:8000/vm-quick.ps1 -UseBasicParsing | iex
#
# For each build (ARM64, x64, 32-bit x86) it downloads haul.exe from the Mac and checks:
# it starts without .NET installed, byte-identical downloads, crash + resume, 404, a non-ASCII
# file name and the "downloaded from the internet" mark. Then one real HTTPS download from GitHub.
# The log is sent back to the Mac (BUNDLE/results/). Written for Windows PowerShell 5.1, ASCII only.

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
if (-not $Mac) {
    $Mac = (Get-NetRoute -DestinationPrefix '0.0.0.0/0' | Sort-Object RouteMetric | Select-Object -First 1).NextHop
}
$bundle = "http://${Mac}:8000"
$base = "http://${Mac}:8765"
$work = Join-Path $env:TEMP 'haul-vm-quick'
if (Test-Path $work) { Remove-Item -Recurse -Force $work }
New-Item -ItemType Directory $work | Out-Null
$script:log = New-Object System.Collections.Generic.List[string]
$script:failures = 0

function Say([string]$line) { Write-Host $line; $script:log.Add($line) }
function Check([bool]$ok, [string]$what) {
    if ($ok) { Say "PASS $what" } else { Say "FAIL $what"; $script:failures++ }
}
function Sha([string]$path) { (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLower() }

function Start-Haul([string]$exe, [string[]]$argv) {
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $exe
    $psi.Arguments = ($argv | ForEach-Object { '"' + $_ + '"' }) -join ' '
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = [Text.Encoding]::UTF8
    $psi.StandardErrorEncoding = [Text.Encoding]::UTF8
    [Diagnostics.Process]::Start($psi)
}
function Run([string]$exe, [string[]]$argv) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $p = Start-Haul $exe $argv
    $out = $p.StandardOutput.ReadToEndAsync()
    $err = $p.StandardError.ReadToEndAsync()
    $p.WaitForExit()
    [pscustomobject]@{ Code = $p.ExitCode; Out = $out.Result; Err = $err.Result; Seconds = $sw.Elapsed.TotalSeconds }
}
function PeMachine([string]$path) {
    $b = [IO.File]::ReadAllBytes($path)
    $pe = [BitConverter]::ToInt32($b, 0x3C)
    switch ([BitConverter]::ToUInt16($b, $pe + 4)) { 0x8664 { 'x64' } 0xAA64 { 'ARM64' } 0x14C { 'x86 (32-bit)' } default { 'unknown' } }
}

$os = Get-CimInstance Win32_OperatingSystem
Say "Haul quick VM test $(Get-Date -Format s)"
Say "Windows: $($os.Caption) $($os.Version) build $($os.BuildNumber), CPU arch $env:PROCESSOR_ARCHITECTURE"
$dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue) -or (Test-Path "$env:ProgramFiles\dotnet\dotnet.exe")
Say ("NET installed on this PC: " + $(if ($dotnet) { 'yes (test still valid, but not a clean PC)' } else { 'no (good: proves haul.exe needs nothing)' }))
Say "Mac test server: $Mac"

$sums = @{}
foreach ($line in (Invoke-WebRequest "$bundle/sums.txt" -UseBasicParsing).Content -split "`n") {
    if ($line.Trim()) { $h, $n = $line.Trim() -split '\s+', 2; $sums[$n] = $h }
}

$native = $null
foreach ($arch in 'arm64', 'x64', 'x86') {
    Say ""
    Say "=== haul-$arch.exe ==="
    $dir = Join-Path $work $arch
    $out = Join-Path $dir 'out'
    New-Item -ItemType Directory $out -Force | Out-Null
    $exe = Join-Path $dir 'haul.exe'
    Invoke-WebRequest "$bundle/haul-$arch.exe" -OutFile $exe -UseBasicParsing
    Say "file is built for: $(PeMachine $exe), $([math]::Round((Get-Item $exe).Length / 1MB, 1)) MB"

    $r = Run $exe @('--help')
    Check ($r.Code -eq 0 -and $r.Out -match 'usage: haul') "$arch starts with nothing installed (--help)"
    if ($r.Code -ne 0) { Say "  exit $($r.Code): $($r.Err.Trim())"; continue }

    $r = Run $exe @('-q', '-d', $out, "$base/big.bin")
    $f = Join-Path $out 'big.bin'
    Check ($r.Code -eq 0 -and (Test-Path $f) -and (Sha $f) -eq $sums['big.bin']) ("$arch 30 MB download is byte-identical ({0:N1} s)" -f $r.Seconds)

    $r = Run $exe @('-q', '-c', '3', '--fixed', '-d', $out, "$base/odd.bin")
    $f = Join-Path $out 'odd.bin'
    Check ($r.Code -eq 0 -and (Sha $f) -eq $sums['odd.bin']) "$arch odd-sized file with 3 fixed connections"

    # Crash in the middle (like Task Manager > End task), then run the same command again.
    $crashDir = Join-Path $dir 'crash'
    New-Item -ItemType Directory $crashDir -Force | Out-Null
    $p = Start-Haul $exe @('-c', '4', '--fixed', '-q', '-d', $crashDir, "$base/big.bin")
    Start-Sleep -Milliseconds 2500
    $p.Kill(); $p.WaitForExit()
    $part = Join-Path $crashDir 'big.bin.haul'
    $state = Join-Path $crashDir 'big.bin.haul-state'
    Check ((Test-Path $part) -and (Test-Path $state)) "$arch partial file and saved progress survive a crash"
    $r = Run $exe @('-c', '4', '--fixed', '-q', '-d', $crashDir, "$base/big.bin")
    $f = Join-Path $crashDir 'big.bin'
    Check ($r.Code -eq 0 -and (Sha $f) -eq $sums['big.bin'] -and -not (Test-Path $part) -and -not (Test-Path $state)) "$arch resume after crash is byte-identical, partial files cleaned up"
    Check ($r.Seconds -lt 3.4) ("$arch resume continued instead of starting over ({0:N1} s, full is ~3.8 s)" -f $r.Seconds)

    $r = Run $exe @('-q', '-d', $out, "$base/missing.bin")
    Check ($r.Code -eq 1 -and $r.Err -match '404') "$arch 404 is reported (exit 1)"

    $name = 'vid' + [char]0xE9 + 'o ' + [char]0x65E5 + [char]0x672C + [char]0x8A9E + '.bin'
    $target = Join-Path $out $name
    $r = Run $exe @('-q', '-o', $target, "$base/uni.bin")
    Check ($r.Code -eq 0 -and (Test-Path -LiteralPath $target) -and (Sha $target) -eq $sums['uni.bin']) "$arch non-ASCII file name"

    $zone = Get-Content -LiteralPath (Join-Path $out 'big.bin') -Stream Zone.Identifier -ErrorAction SilentlyContinue
    Check (($zone -join "`n") -match 'ZoneId=3') "$arch finished file has the 'downloaded from the internet' mark"

    if ($r.Code -eq 0 -and -not $native) { $native = $exe }
}

# One real HTTPS download from the internet (yt-dlp 2026.12.06 from GitHub, known checksum).
Say ""
Say "=== real HTTPS download ==="
if ($native) {
    $dir = Join-Path $work 'internet'
    $r = Run $native @('-q', '-d', $dir, 'https://github.com/yt-dlp/yt-dlp/releases/download/2026.12.06/yt-dlp.exe')
    $f = Join-Path $dir 'yt-dlp.exe'
    $ok = $r.Code -eq 0 -and (Test-Path $f) -and (Sha $f) -eq 'ac8abef21e2c2a6a341cff7969b05497aad40390b22beb5ab1bd1cdcf8792df5'
    Check $ok ("GitHub download (redirect + TLS) is byte-identical ({0:N1} s)" -f $r.Seconds)
    if (-not $ok) { Say "  exit $($r.Code): $($r.Err.Trim())" }
}

Say ""
Say "$($script:failures) failure(s)"
$text = [Text.Encoding]::UTF8.GetBytes(($script:log -join "`r`n") + "`r`n")
try {
    Invoke-WebRequest "$bundle/results/quick-$(Get-Date -Format yyyyMMdd-HHmmss).txt" -Method Post -Body $text -UseBasicParsing | Out-Null
    Write-Host "Results sent to the Mac."
} catch { Write-Host "Could not send results to the Mac: $_" }
