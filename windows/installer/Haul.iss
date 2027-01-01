; Haul for Windows - one installer for every Windows 10/11 PC (Inno Setup 6.3+ or 7).
;
; It holds three complete builds and installs only the one that matches the PC:
;   Windows 11 on ARM (Snapdragon, Surface)      -> ARM64 build (native)
;   64-bit Intel/AMD Windows                      -> x64 build
;   32-bit Windows, and Windows 10 on ARM         -> x86 build (Windows 10 on ARM cannot run x64 programs, and
;                                                    current .NET does not support ARM64 there)
; Per-user, no admin password: %LOCALAPPDATA%\Programs\Haul. Nothing else to install (.NET, yt-dlp, ffmpeg and
; QuickJS are inside). See README.md next to this file for how to build it.
;
; Build (from windows\, after the dotnet publish + fetch-tools steps in README.md):
;   ISCC.exe /DVersion=0.1.0 installer\Haul.iss        -> dist\Haul-Setup-0.1.0.exe
;
; Inputs (each folder per architecture: win-x64, win-arm64, win-x86); override with /DAppBuild=... etc.:
;   AppBuild\win-ARCH\    dotnet publish src\Haul.App and src\Haul.Cli (-p:HaulCliName=haul-cli) into the same folder,
;                         both with -p:PublishSingleFile=false: Haul.exe + haul-cli.exe sharing one .NET runtime
;   ToolsBuild\win-ARCH\  scripts\fetch-tools.py --built ...                     (yt-dlp, qjs, ffmpeg, ffprobe, licences)
;
; Test switch: /HAULARCH=x86|x64|arm64 installs that build instead, if this PC can run it (CI uses it to test the
; 32-bit build on a 64-bit machine). It is ignored for a build the PC cannot run.

#if VER < EncodeVer(6, 3, 0)
  #error Inno Setup 6.3 or newer is needed (x64compatible, IsX64Compatible).
#endif

#ifndef Version
  #define Version "0.1.3"
#endif
#ifndef AppBuild
  #define AppBuild "..\stage"
#endif
#ifndef CliBuild
  #define CliBuild "..\artifacts"
#endif
#ifndef ToolsBuild
  #define ToolsBuild "..\vendor"
#endif

[Setup]
; Never change AppId: it is how Windows and this installer recognise an existing Haul for upgrades and uninstall.
AppId={{CEBA3C5C-44A4-42FD-A334-4299186E69A8}
AppName=Haul
AppVersion={#Version}
AppVerName=Haul {#Version}
AppPublisher=Haul
AppComments=Download manager for files and videos
VersionInfoVersion={#Version}
VersionInfoProductName=Haul
VersionInfoDescription=Haul Setup
VersionInfoCompany=Haul

; Per-user install, no admin rights ({userpf} = %LOCALAPPDATA%\Programs).
PrivilegesRequired=lowest
DefaultDirName={userpf}\Haul
DisableProgramGroupPage=yes
UsePreviousAppDir=yes

; Runs on every Windows 10/11 PC; 64-bit mode on x64 and Windows 11 on ARM (both "x64compatible").
; The [Files] Check functions below pick which build is copied.
ArchitecturesAllowed=x86compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0

; A running Haul is closed (forced if it does not respond) so its files can be replaced during an upgrade.
CloseApplications=force
CloseApplicationsFilter=*.exe,*.dll
RestartApplications=no

OutputDir=..\dist
OutputBaseFilename=Haul-Setup-{#Version}
SetupIconFile=..\src\Haul.App\Haul.ico
UninstallDisplayIcon={app}\Haul.exe
UninstallDisplayName=Haul
WizardStyle=modern
Compression=lzma2/ultra64
SolidCompression=yes
LZMAUseSeparateProcess=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Messages]
WinVersionTooLowError=Haul needs Windows 10 or Windows 11.

[Tasks]
Name: "desktopicon"; Description: "Put a Haul icon on the &desktop"; GroupDescription: "Shortcuts:"; Flags: unchecked

[InstallDelete]
; Fresh copies on every install/upgrade, so no stale files are left behind.
Type: filesandordirs; Name: "{app}\BrowserExtension"
Type: filesandordirs; Name: "{app}\tools"
; Haul 0.1.1 kept a one-file yt-dlp.exe here, which starts slowly. Now yt-dlp comes unpacked in tools\yt-dlp.
Type: files; Name: "{localappdata}\Haul\bin\yt-dlp.exe"

[Files]
; --- Every PC ---
Source: "..\..\BrowserExtension\*"; DestDir: "{app}\BrowserExtension"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "LICENSES.txt"; DestDir: "{app}"; Flags: ignoreversion

; --- Windows 11 on ARM: ARM64 build ---
; Haul.exe and haul.exe would be the same file name on Windows (names ignore case), so the command-line tool is
; installed as haul-cli.exe. Same folder, so it finds the helpers in tools\ next to it like Haul.exe does.
Source: "{#AppBuild}\win-arm64\*"; DestDir: "{app}"; Excludes: "*.pdb,\BrowserExtension"; Flags: ignoreversion recursesubdirs createallsubdirs solidbreak; Check: InstallArm64
Source: "{#ToolsBuild}\win-arm64\*"; DestDir: "{app}\tools"; Flags: ignoreversion recursesubdirs createallsubdirs; Check: InstallArm64

; --- 64-bit Intel/AMD: x64 build ---
Source: "{#AppBuild}\win-x64\*"; DestDir: "{app}"; Excludes: "*.pdb,\BrowserExtension"; Flags: ignoreversion recursesubdirs createallsubdirs solidbreak; Check: InstallX64
Source: "{#ToolsBuild}\win-x64\*"; DestDir: "{app}\tools"; Flags: ignoreversion recursesubdirs createallsubdirs; Check: InstallX64

; --- 32-bit Windows and Windows 10 on ARM: x86 build ---
Source: "{#AppBuild}\win-x86\*"; DestDir: "{app}"; Excludes: "*.pdb,\BrowserExtension"; Flags: ignoreversion recursesubdirs createallsubdirs solidbreak; Check: InstallX86
Source: "{#ToolsBuild}\win-x86\*"; DestDir: "{app}\tools"; Flags: ignoreversion recursesubdirs createallsubdirs; Check: InstallX86

[Icons]
Name: "{autoprograms}\Haul"; Filename: "{app}\Haul.exe"; Comment: "Download files and videos"
Name: "{autodesktop}\Haul"; Filename: "{app}\Haul.exe"; Comment: "Download files and videos"; Tasks: desktopicon

[Registry]
; haul:// links, exactly as Haul.exe itself writes them on every start (WindowsIntegration.RegisterProtocol),
; so links work before the first start. Removed on uninstall.
Root: HKCU; Subkey: "Software\Classes\haul"; ValueType: string; ValueName: ""; ValueData: "URL:Haul link"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\haul"; ValueType: string; ValueName: "URL Protocol"; ValueData: ""
Root: HKCU; Subkey: "Software\Classes\haul\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: """{app}\Haul.exe"",0"
Root: HKCU; Subkey: "Software\Classes\haul\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\Haul.exe"" ""%1"""

[Run]
Filename: "{app}\Haul.exe"; Description: "Start Haul"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
Type: dirifempty; Name: "{app}"

[Code]
const
  RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';

var
  InstallArch: String;      { 'arm64', 'x64' or 'x86' }
  RemoveUserData: Boolean;  { uninstall: also delete %LOCALAPPDATA%\Haul }

{ True if the command line has this switch (e.g. /REMOVEUSERDATA), any letter case. }
function HasSwitch(const Name: String): Boolean;
var
  I: Integer;
begin
  Result := False;
  for I := 1 to ParamCount do
    if CompareText(ParamStr(I), Name) = 0 then
      Result := True;
end;

{ Which build this PC gets. 64-bit install mode is on for x64 Windows and Windows 11 on ARM (ArchitecturesInstallIn64BitMode).
  Windows 10 on ARM and 32-bit Windows stay in 32-bit mode and get the x86 build, so x64 files never go on an ARM PC. }
function ChooseArch: String;
var
  Forced: String;
begin
  if Is64BitInstallMode and IsArm64 then
    Result := 'arm64'
  else if Is64BitInstallMode then
    Result := 'x64'
  else
    Result := 'x86';

  Forced := Lowercase(ExpandConstant('{param:HAULARCH|}'));
  if Forced <> '' then begin
    if (Forced = 'x86') or ((Forced = 'x64') and IsX64Compatible) or ((Forced = 'arm64') and IsArm64 and Is64BitInstallMode) then
      Result := Forced
    else
      Log('Ignoring /HAULARCH=' + Forced + ': this PC cannot run that build.');
  end;
end;

function InitializeSetup: Boolean;
begin
  InstallArch := ChooseArch;
  if Is64BitInstallMode then
    Log('Haul: installing the ' + InstallArch + ' build (64-bit install mode)')
  else
    Log('Haul: installing the ' + InstallArch + ' build (32-bit install mode)');
  Result := True;
end;

function InstallArm64: Boolean;
begin
  Result := InstallArch = 'arm64';
end;

function InstallX64: Boolean;
begin
  Result := InstallArch = 'x64';
end;

function InstallX86: Boolean;
begin
  Result := InstallArch = 'x86';
end;

function PowerShellPath: String;
begin
  if IsWin64 and FileExists(ExpandConstant('{sysnative}\WindowsPowerShell\v1.0\powershell.exe')) then
    Result := ExpandConstant('{sysnative}\WindowsPowerShell\v1.0\powershell.exe')
  else
    Result := ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe');
end;

{ The program a Run entry starts: the quoted first part, or everything up to the first space. }
function RunEntryProgram(Value: String): String;
var
  P: Integer;
begin
  Value := Trim(Value);
  if (Length(Value) > 0) and (Value[1] = '"') then begin
    Delete(Value, 1, 1);
    P := Pos('"', Value);
    if P > 0 then Result := Copy(Value, 1, P - 1) else Result := Value;
  end else begin
    P := Pos(' ', Value);
    if P > 0 then Result := Copy(Value, 1, P - 1) else Result := Value;
  end;
end;

{ Deletes a folder, retrying for a few seconds while a just-stopped process still holds files in it. }
procedure DelTreeRetry(Dir: String);
var
  I: Integer;
begin
  if not DirExists(Dir) then begin
    Log('Nothing to remove at ' + Dir);
    Exit;
  end;
  for I := 1 to 20 do begin
    if not DirExists(Dir) then begin
      Log('Removed ' + Dir);
      Exit;
    end;
    if not DelTree(Dir, True, True, True) then Log('DelTree reported a problem with ' + Dir + ' (try ' + IntToStr(I) + ')');
    if not DirExists(Dir) then begin
      Log('Removed ' + Dir);
      Exit;
    end;
    Sleep(500);
  end;
  Log('Could not fully remove ' + Dir);
end;

{ "Start Haul with Windows" (written by Haul.exe itself): removed if it starts this copy of Haul, or a Haul.exe
  that no longer exists. The path may be in short (8.3) or long form. Every decision is logged. }
procedure RemoveRunEntry(When: String);
var
  Value, Prog: String;
  Ours: Boolean;
begin
  if not RegQueryStringValue(HKCU, RunKey, 'Haul', Value) then begin
    Log('Run entry (' + When + '): none');
    Exit;
  end;
  Prog := RunEntryProgram(Value);
  Ours := Pos(Lowercase(ExpandConstant('{app}\Haul.exe')), Lowercase(Value)) > 0;
  if not Ours then
    Ours := (CompareText(ExtractFileName(Prog), 'Haul.exe') = 0) and not FileExists(Prog);
  if Ours then begin
    if RegDeleteValue(HKCU, RunKey, 'Haul') then
      Log('Run entry (' + When + '): removed ' + Value)
    else
      Log('Run entry (' + When + '): could not remove ' + Value);
  end else
    Log('Run entry (' + When + '): kept, it starts another program: ' + Value);
end;

{ Stops Haul and its helpers if they run from the install folder (the uninstaller itself is left alone),
  so every file can be removed. Uses Windows' process list (WMI), which works for 32- and 64-bit processes alike. }
procedure StopProcessesIn(Folder: String);
var
  Dir, Script: String;
  Code: Integer;
begin
  Dir := AddBackslash(Folder);
  StringChangeEx(Dir, '''', '''''', True);
  { Paths are compared in their short (8.3) form too: Windows may report a running program's path in long form
    while the install folder is in short form (or the other way round). Each process is stopped and waited for. }
  Script :=
    '$f = New-Object -ComObject Scripting.FileSystemObject; ' +
    '$d = ''' + Dir + '''; $ds = $d; ' +
    'try { $ds = $f.GetFolder($d).ShortPath.TrimEnd([char]92) + [char]92 } catch { }; ' +
    'Get-CimInstance Win32_Process | Where-Object { $p = $_.ExecutablePath; if (-not $p -or $_.Name -like ''unins*'') { $false } else { ' +
    'try { $s = $f.GetFile($p).ShortPath } catch { $s = $p }; ' +
    '$s.StartsWith($ds, [StringComparison]::OrdinalIgnoreCase) -or $p.StartsWith($d, [StringComparison]::OrdinalIgnoreCase) } } | ' +
    'ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue; ' +
    'Wait-Process -Id $_.ProcessId -Timeout 20 -ErrorAction SilentlyContinue }';
  { 64-bit PowerShell on 64-bit Windows even when this (32-bit build) uninstaller runs in 32-bit mode. }
  if Exec(PowerShellPath,
          '-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command "' + Script + '"',
          '', SW_HIDE, ewWaitUntilTerminated, Code) then
    Log('Stopped running Haul processes (PowerShell exit code ' + IntToStr(Code) + ')')
  else
    Log('Could not run PowerShell to stop Haul: ' + SysErrorMessage(Code));
end;

{ Haul itself runs from the install folder; its helpers (yt-dlp, ffmpeg, qjs) may run from its working copies in
  %LOCALAPPDATA%\Haul\bin, which can't be removed while one of them runs. }
procedure StopRunningHaul;
begin
  StopProcessesIn(ExpandConstant('{app}'));
  StopProcessesIn(ExpandConstant('{localappdata}\Haul\bin'));
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Value: String;
begin
  if CurUninstallStep = usUninstall then begin
    if UninstallSilent then
      RemoveUserData := HasSwitch('/REMOVEUSERDATA')
    else
      RemoveUserData := MsgBox('Also remove your Haul settings and download list?' + #13#10#13#10 +
        'Choose No to keep them, so they are still there if you install Haul again.' + #13#10 +
        'Files you have downloaded are never removed.',
        mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES;
    StopRunningHaul;
    RemoveRunEntry('Haul stopped');
  end;

  if CurUninstallStep = usPostUninstall then begin
    RemoveRunEntry('after uninstall');
    { haul:// links (also listed in [Registry]; Haul.exe may have re-written it). }
    RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\haul');
    { Haul's working copies of its helpers are program files, not user data. }
    DelTreeRetry(ExpandConstant('{localappdata}\Haul\bin'));
    DelTreeRetry(ExpandConstant('{localappdata}\Haul\player-cache'));
    if RemoveUserData then begin
      Log('Removing settings and download list in ' + ExpandConstant('{localappdata}\Haul'));
      DelTreeRetry(ExpandConstant('{localappdata}\Haul'));
    end;
  end;
end;
