<#
Lists every program file (exe, dll, pyd...) of an installed Haul with its Authenticode signature: who signed it, or nobody.
If yt-dlp is the one-file kind, it is also started against a silent server on this PC, to see the files it unpacks to a
temporary folder. (The unpacked kind keeps them in an _internal folder, which is listed like everything else.)
It only reads and reports: no setting is changed, nothing is sent anywhere, no administrator rights needed.

  powershell -NoProfile -ExecutionPolicy Bypass -File signature-audit.ps1 [-InstallDir DIR] [-Out DIR] [-Setup FILE] [-Also DIR,DIR] [-Events]

  -InstallDir  default: %LOCALAPPDATA%\Programs\Haul
  -Out         folder for signature-audit.csv and signature-audit.md (default: the current folder)
  -Setup       also check this Haul-Setup-X.exe
  -Also        also list these folders (e.g. an extracted yt-dlp_win.zip, to compare it with the one-file yt-dlp)
  -Events      also list what Windows' app control blocked, if the log mentions Haul or its helpers

Exit code: 0 = report written, 1 = Haul not found or a file's signature is damaged (HashMismatch).
Works in Windows PowerShell 5.1 and PowerShell 7. ASCII only on purpose (5.1 misreads UTF-8 without a BOM).
#>
param(
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA 'Programs\Haul'),
    [string]$Out = '.',
    [string]$Setup = '',
    [string[]]$Also = @(),
    [switch]$Events
)
$ErrorActionPreference = 'Stop'

function Test-PE([string]$Path) {
    # By content, not by name: "MZ", then "PE\0\0" where the header says.
    try { $s = [IO.File]::Open($Path, 'Open', 'Read', 'ReadWrite, Delete') } catch { return $false }
    try {
        $b = New-Object byte[] 64
        if ($s.Read($b, 0, 64) -lt 64 -or $b[0] -ne 0x4D -or $b[1] -ne 0x5A) { return $false }
        $offset = [BitConverter]::ToInt32($b, 60)
        if ($offset -le 0 -or $offset -gt $s.Length - 4) { return $false }
        [void]$s.Seek($offset, 'Begin')
        if ($s.Read($b, 0, 4) -lt 4) { return $false }
        return ($b[0] -eq 0x50 -and $b[1] -eq 0x45 -and $b[2] -eq 0 -and $b[3] -eq 0)
    } finally { $s.Dispose() }
}

$rows = New-Object System.Collections.ArrayList

function Add-File([string]$Place, [string]$Root, [string]$Path) {
    if (-not (Test-PE $Path)) { return }
    $size = (Get-Item -LiteralPath $Path -Force).Length
    $signer = ''; $stamped = $false
    try {
        $sig = Get-AuthenticodeSignature -LiteralPath $Path
        $status = [string]$sig.Status
        if ($sig.SignerCertificate) { $signer = $sig.SignerCertificate.GetNameInfo('SimpleName', $false) }
        $stamped = [bool]$sig.TimeStamperCertificate
    } catch { $status = 'Unreadable: ' + $_.Exception.Message }
    $sha = ''
    try { $sha = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLower() } catch { }
    [void]$rows.Add([pscustomobject]@{
        Place = $Place; File = $Path.Substring($Root.Length).TrimStart('\'); Status = $status; Signer = $signer
        Timestamped = $stamped; Size = $size; Sha256 = $sha })
}

function Add-Folder([string]$Place, [string]$Root) {
    if (-not (Test-Path -LiteralPath $Root)) { return }
    $Root = (Get-Item -LiteralPath $Root -Force).FullName
    Get-ChildItem -LiteralPath $Root -Recurse -File -Force | ForEach-Object { Add-File $Place $Root $_.FullName }
}

# The one-file yt-dlp.exe unpacks itself on every start and deletes the files when it ends, so look while it runs: it asks
# a server on this PC that never answers. Its temporary folder is a private one, so only its files are there.
function Add-Unpacked([string]$Ytdlp) {
    $temp = Join-Path ([IO.Path]::GetTempPath()) ('haul-audit-' + [Guid]::NewGuid().ToString('N'))
    [void](New-Item -ItemType Directory -Path $temp)
    $listener = New-Object System.Net.Sockets.TcpListener ([System.Net.IPAddress]::Loopback, 0)
    $process = $null
    try {
        $listener.Start()
        $start = New-Object System.Diagnostics.ProcessStartInfo
        $start.FileName = $Ytdlp
        $start.Arguments = '--ignore-config --proxy "" --socket-timeout 300 http://127.0.0.1:' + $listener.LocalEndpoint.Port + '/x'
        $start.UseShellExecute = $false
        $start.CreateNoWindow = $true
        $start.EnvironmentVariables['TEMP'] = $temp
        $start.EnvironmentVariables['TMP'] = $temp
        try { $process = [System.Diagnostics.Process]::Start($start) }
        catch { return 'yt-dlp.exe could not be started: ' + $_.Exception.Message }
        $limit = (Get-Date).AddSeconds(120)
        while (-not $listener.Pending() -and -not $process.HasExited -and (Get-Date) -lt $limit) { Start-Sleep -Milliseconds 200 }
        $connected = $listener.Pending()
        Get-ChildItem -LiteralPath $temp -Directory -Force | ForEach-Object { Add-Folder 'unpacked by yt-dlp' $_.FullName }
        if (-not $connected) { return 'yt-dlp.exe ended or hung before it was fully loaded; the list of unpacked files may be incomplete.' }
        return ''
    } finally {
        if ($process -and -not $process.HasExited) { cmd.exe /c "taskkill /PID $($process.Id) /T /F >nul 2>&1"; [void]$process.WaitForExit(10000) }
        $listener.Stop()
        for ($i = 0; $i -lt 10 -and (Test-Path -LiteralPath $temp); $i++) {
            Remove-Item -LiteralPath $temp -Recurse -Force -ErrorAction SilentlyContinue
            if (Test-Path -LiteralPath $temp) { Start-Sleep -Milliseconds 500 }
        }
    }
}

if (-not (Test-Path -LiteralPath (Join-Path $InstallDir 'Haul.exe'))) {
    Write-Host "Haul.exe was not found in $InstallDir. Use -InstallDir."
    exit 1
}
$notes = @()
if ($Setup) { $f = Get-Item -LiteralPath $Setup; Add-File 'setup' $f.DirectoryName $f.FullName }
Add-Folder 'installed' $InstallDir
$copies = Join-Path $env:LOCALAPPDATA 'Haul\bin'
Add-Folder 'helper copies' $copies
foreach ($folder in $Also) { Add-Folder ('also: ' + (Split-Path $folder -Leaf)) $folder }
$ytdlp = @($copies, (Join-Path $InstallDir 'tools')) | Where-Object { Test-Path -LiteralPath $_ } |
    ForEach-Object { Get-ChildItem -LiteralPath $_ -Recurse -File -Filter 'yt-dlp.exe' } | Select-Object -First 1
if (-not $ytdlp) { $notes += 'yt-dlp.exe is missing.' }
elseif (Test-Path -LiteralPath (Join-Path $ytdlp.DirectoryName '_internal')) { $notes += 'yt-dlp is the unpacked kind: its parts are in _internal, nothing is unpacked while it runs.' }
else { $note = Add-Unpacked $ytdlp.FullName; if ($note) { $notes += $note } }

# Report ---------------------------------------------------------------------------------------------------------
[void](New-Item -ItemType Directory -Path $Out -Force)
$Out = (Get-Item -LiteralPath $Out).FullName
$sorted = $rows | Sort-Object Place, @{ Expression = { $_.Status -eq 'Valid' } }, File
$sorted | Export-Csv -LiteralPath (Join-Path $Out 'signature-audit.csv') -NoTypeInformation -Encoding UTF8

$md = New-Object System.Collections.ArrayList
[void]$md.Add('# Signatures of the program files Haul uses')
[void]$md.Add('')
[void]$md.Add('| Where | Files | MB | Valid signature | Not signed | Other |')
[void]$md.Add('|---|---:|---:|---:|---:|---:|')
foreach ($g in ($rows | Group-Object Place)) {
    $valid = @($g.Group | Where-Object { $_.Status -eq 'Valid' }).Count
    $none = @($g.Group | Where-Object { $_.Status -eq 'NotSigned' }).Count
    $mb = ($g.Group | Measure-Object Size -Sum).Sum / 1MB
    $line = '| {0} | {1} | {2:N1} | {3} | {4} | {5} |' -f $g.Name, $g.Count, $mb, $valid, $none, ($g.Count - $valid - $none)
    [void]$md.Add($line)
}
[void]$md.Add('')
[void]$md.Add('Signers: ' + (($rows | Where-Object { $_.Signer } | Group-Object Signer | Sort-Object Count -Descending | ForEach-Object { '{0} ({1})' -f $_.Name, $_.Count }) -join ', '))
[void]$md.Add('')
[void]$md.Add('## Files without a valid signature')
[void]$md.Add('')
[void]$md.Add('| Where | File | Status | Signer | Bytes |')
[void]$md.Add('|---|---|---|---|---:|')
foreach ($r in ($sorted | Where-Object { $_.Status -ne 'Valid' })) { [void]$md.Add(('| {0} | {1} | {2} | {3} | {4} |' -f $r.Place, $r.File, $r.Status, $r.Signer, $r.Size)) }
foreach ($n in $notes) { [void]$md.Add(''); [void]$md.Add('Note: ' + $n) }

if ($Events) {
    [void]$md.Add(''); [void]$md.Add('## Blocked by Windows app control'); [void]$md.Add('')
    # 3077 = blocked, 3033 = signature level not met. Only entries about Haul are listed.
    try {
        $found = @(Get-WinEvent -FilterHashtable @{ LogName = 'Microsoft-Windows-CodeIntegrity/Operational'; Id = 3077, 3033 } -MaxEvents 2000 |
            Where-Object { $_.Message -match 'haul|yt-dlp|ffmpeg|ffprobe|qjs|_MEI' })
        if ($found.Count -eq 0) { [void]$md.Add('Nothing about Haul in the log.') }
        foreach ($e in $found) { [void]$md.Add(('- {0:u} event {1}: {2}' -f $e.TimeCreated, $e.Id, (($e.Message -split "`r?`n")[0] -replace [regex]::Escape($env:USERNAME), 'USER'))) }
    } catch { [void]$md.Add('No entries could be read: ' + $_.Exception.Message) }
}
$text = $md -join "`r`n"
[IO.File]::WriteAllText((Join-Path $Out 'signature-audit.md'), $text + "`r`n", (New-Object System.Text.UTF8Encoding $false))
Write-Host $text
Write-Host ''
Write-Host ('TOTAL {0} program files, {1} without a valid signature. Written to {2}' -f $rows.Count, @($rows | Where-Object { $_.Status -ne 'Valid' }).Count, $Out)
if (@($rows | Where-Object { $_.Status -eq 'HashMismatch' }).Count -gt 0) { Write-Host 'FAIL: a signed file was changed after signing (HashMismatch).'; exit 1 }
exit 0
