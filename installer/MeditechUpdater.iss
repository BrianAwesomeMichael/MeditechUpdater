; Meditech Updater installer (Inno Setup 6). Build with ..\build.ps1, which passes the version.
;
; - Per user, no admin: %LOCALAPPDATA%\Programs\MeditechUpdater, started at login (HKCU Run).
;   It runs as the person, so it can update programs installed for that person (or into folders they can write).
; - Registers itself under HKCU\Software\Meditech\Apps\MeditechUpdater like any other program, so it
;   updates itself through the same catalog.
; - Silent: MeditechUpdater-Setup.exe /VERYSILENT. Programs' installers bundle it (BundleUpdater.iss).
; - Uninstall removes it, its login entry and its registration. Programs it looked after stay installed.

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef SourceExe
  #define SourceExe "..\dist\app\MeditechUpdater.exe"
#endif

[Setup]
AppId={{3C1E6F0A-6B2D-4E58-9A51-7D2F0C9B8E14}
AppName=Meditech Updater
AppVersion={#AppVersion}
AppVerName=Meditech Updater {#AppVersion}
AppPublisher=Meditech
VersionInfoVersion={#AppVersion}
DefaultDirName={localappdata}\Programs\MeditechUpdater
DisableDirPage=yes
DisableProgramGroupPage=yes
DisableReadyPage=yes
DisableWelcomePage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
WizardStyle=modern
CloseApplications=no
OutputDir=..\dist
OutputBaseFilename=MeditechUpdater-Setup-{#AppVersion}
Compression=lzma2/max
SolidCompression=yes
UninstallDisplayName=Meditech Updater
UninstallDisplayIcon={app}\MeditechUpdater.exe

[Files]
Source: "{#SourceExe}"; DestDir: "{app}"; DestName: "MeditechUpdater.exe"; Flags: ignoreversion

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "MeditechUpdater"; ValueData: """{app}\MeditechUpdater.exe"""; Flags: uninsdeletevalue
Root: HKCU; Subkey: "Software\Meditech\Apps\MeditechUpdater"; ValueType: string; ValueName: "Version"; ValueData: "{#AppVersion}"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Meditech\Apps\MeditechUpdater"; ValueType: string; ValueName: "InstallDir"; ValueData: "{app}"
Root: HKCU; Subkey: "Software\Meditech\Apps\MeditechUpdater"; ValueType: string; ValueName: "Exe"; ValueData: "MeditechUpdater.exe"

[Run]
; Also on a silent install (and after updating itself): it should be running afterwards.
Filename: "{app}\MeditechUpdater.exe"; Flags: nowait runasoriginaluser

[UninstallRun]
Filename: "{sys}\taskkill.exe"; Parameters: "/F /IM MeditechUpdater.exe /FI ""USERNAME eq {username}"""; Flags: runhidden waituntilterminated; RunOnceId: "StopUpdater"

[UninstallDelete]
Type: filesandordirs; Name: "{localappdata}\MeditechUpdater\downloads"

[Code]
// Stop the running copy (it's idle between checks, or it's the one that started this update).
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  rc: Integer;
begin
  Exec(ExpandConstant('{sys}\taskkill.exe'),
       '/F /IM MeditechUpdater.exe /FI "USERNAME eq ' + GetUserNameString + '"',
       '', SW_HIDE, ewWaitUntilTerminated, rc);
  Sleep(1000);
  Result := '';
end;
