# Full Windows test (same as the GitHub Windows job), inside a Windows on ARM VM.
#
# Run in PowerShell inside the VM AFTER vm-quick.ps1 (the Mac runs windows/tests/vm-host.py):
#   iwr http://192.168.64.1:8000/vm-full.ps1 -UseBasicParsing | iex
#
# Gets the .NET 10 SDK, a portable Python and the source from the Mac (checksums verified),
# unpacked into %LOCALAPPDATA%\HaulTest only - no installers, no admin, nothing system-wide.
# Delete that folder to remove everything. Then: all engine tests (incl. the 2 GB NTFS test),
# and cli_e2e.py against the ARM64, x64 and 32-bit haul.exe. The log goes back to the Mac.

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
if (-not $Mac) {
    $Mac = (Get-NetRoute -DestinationPrefix '0.0.0.0/0' | Sort-Object RouteMetric | Select-Object -First 1).NextHop
}
$bundle = "http://${Mac}:8000"
$root = Join-Path $env:LOCALAPPDATA 'HaulTest'
$logFile = Join-Path $root 'full-log.txt'
New-Item -ItemType Directory $root -Force | Out-Null
Add-Type -AssemblyName System.IO.Compression.FileSystem
"Haul full VM test $(Get-Date -Format s)" | Set-Content $logFile -Encoding UTF8

function Say([string]$line) { Write-Host $line; Add-Content $logFile $line -Encoding UTF8 }
function Send-Log {
    try {
        $bytes = [IO.File]::ReadAllBytes($logFile)
        Invoke-WebRequest "$bundle/results/full-$(Get-Date -Format yyyyMMdd-HHmmss).txt" -Method Post -Body $bytes -UseBasicParsing | Out-Null
        Write-Host "Results sent to the Mac."
    } catch { Write-Host "Could not send results to the Mac: $_" }
}
# Runs a program, shows its output live and appends it to the log. Returns the exit code.
function Exec([string]$exe, [string[]]$argv) {
    $ErrorActionPreference = 'Continue'
    & $exe @argv 2>&1 | ForEach-Object { $line = "$_"; Write-Host $line; Add-Content $logFile $line -Encoding UTF8 }
    $LASTEXITCODE
}

$expected = @{}
foreach ($line in (Invoke-WebRequest "$bundle/bundle.sha256" -UseBasicParsing).Content -split "`n") {
    if ($line.Trim()) { $h, $n = $line.Trim() -split '\s+', 2; $expected[$n] = $h }
}
function Fetch([string]$name, [string]$unpackTo) {
    $zip = Join-Path $root $name
    if (-not (Test-Path $zip) -or (Get-FileHash $zip -Algorithm SHA256).Hash.ToLower() -ne $expected[$name]) {
        Say "downloading $name from the Mac..."
        Invoke-WebRequest "$bundle/$name" -OutFile $zip -UseBasicParsing
        if ((Get-FileHash $zip -Algorithm SHA256).Hash.ToLower() -ne $expected[$name]) { throw "checksum mismatch for $name" }
    }
    if (Test-Path $unpackTo) { Remove-Item -Recurse -Force $unpackTo }
    [IO.Compression.ZipFile]::ExtractToDirectory($zip, $unpackTo)
}

$sdkZip = ($expected.Keys | Where-Object { $_ -like 'dotnet-sdk-*' })
$pyZip = ($expected.Keys | Where-Object { $_ -like 'python-*' })
$dotnetDir = Join-Path $root 'dotnet'
$pyDir = Join-Path $root 'python'
$src = Join-Path $root 'src'
if (-not (Test-Path (Join-Path $dotnetDir 'dotnet.exe')) -or -not (Test-Path (Join-Path $dotnetDir "sdk\$(($sdkZip -split '-')[2])"))) {
    Fetch $sdkZip $dotnetDir
}
if (-not (Test-Path (Join-Path $pyDir 'python.exe'))) { Fetch $pyZip $pyDir }
Fetch 'haul-windows-src.zip' $src

$env:DOTNET_ROOT = $dotnetDir
$env:PATH = "$dotnetDir;$env:PATH"
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:HAUL_PYTHON = Join-Path $pyDir 'python.exe'
$env:HAUL_BIG_TEST = '1'
$env:PYTHONIOENCODING = 'utf-8'
$os = Get-CimInstance Win32_OperatingSystem
Say "Windows: $($os.Caption) $($os.Version) build $($os.BuildNumber), CPU arch $env:PROCESSOR_ARCHITECTURE"
Say "dotnet $(& (Join-Path $dotnetDir 'dotnet.exe') --version), $(& $env:HAUL_PYTHON --version)"

$failed = @()
Say ""
Say "=== engine tests (dotnet test) ==="
Push-Location (Join-Path $src 'windows')
try {
    if ((Exec 'dotnet' @('test', '-c', 'Release', '--logger', 'console;verbosity=normal')) -ne 0) { $failed += 'engine tests' }
} finally { Pop-Location }

$e2e = Join-Path $src 'windows\tests\cli_e2e.py'
$rangeserver = Join-Path $src 'Tests\rangeserver.py'
foreach ($arch in 'arm64', 'x64', 'x86') {
    Say ""
    Say "=== cli_e2e with haul-$arch.exe ==="
    $exe = Join-Path $root "haul-$arch.exe"
    Invoke-WebRequest "$bundle/haul-$arch.exe" -OutFile $exe -UseBasicParsing
    if ((Exec $env:HAUL_PYTHON @('-I', $e2e, $exe, $rangeserver)) -ne 0) { $failed += "cli_e2e $arch" }
}

Say ""
if ($failed.Count) { Say "FAILED: $($failed -join ', ')" } else { Say "ALL PASSED" }
Send-Log
