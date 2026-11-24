; Bundles Meditech Updater into a program's installer, as a ticked-by-default option.
;
; In the program's .iss, after its [Setup] section:
;
;   #ifdef UpdaterSetup
;     #include "<path to>\MeditechUpdater\installer\BundleUpdater.iss"
;   #endif
;
; and build it with  ISCC /DUpdaterSetup="<path to>\MeditechUpdater-Setup-x.y.z.exe"  (the program's
; build-installer.ps1 finds the newest one in ..\MeditechUpdater\dist\).
;
; The bundled copy is only installed when:
;  - the box is ticked (silent installs: ticked unless /MERGETASKS="!meditechupdater"),
;  - this install wasn't started by the updater itself (MEDITECHUPDATER_RUNNING=1: reinstalling the updater
;    then would close it in the middle of updating), and
;  - the PC doesn't already have the same or a newer updater.
;
; The program must also register itself for updates, e.g.:
;   [Registry]
;   Root: HKCU; Subkey: "Software\Meditech\Apps\<AppId>"; ValueType: string; ValueName: "Version"; ValueData: "{#AppVersion}"; Flags: uninsdeletekey
;   Root: HKCU; Subkey: "Software\Meditech\Apps\<AppId>"; ValueType: string; ValueName: "InstallDir"; ValueData: "{app}"
;   Root: HKCU; Subkey: "Software\Meditech\Apps\<AppId>"; ValueType: string; ValueName: "Exe"; ValueData: "<name>.exe"

#define BundledUpdaterVersion GetVersionNumbersString(UpdaterSetup)

[Tasks]
Name: "meditechupdater"; Description: "Keep Meditech programs up to date automatically (Meditech Updater)"

[Files]
Source: "{#UpdaterSetup}"; DestDir: "{tmp}"; DestName: "MeditechUpdater-Setup.exe"; Tasks: meditechupdater; Check: MeditechUpdaterWanted; Flags: deleteafterinstall

[Run]
Filename: "{tmp}\MeditechUpdater-Setup.exe"; Parameters: "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART"; Tasks: meditechupdater; Check: MeditechUpdaterWanted; StatusMsg: "Installing Meditech Updater..."; Flags: waituntilterminated

[Code]
function MeditechUpdaterWanted: Boolean;
var
  Installed: String;
  Have, Bundled: Int64;
begin
  Result := GetEnv('MEDITECHUPDATER_RUNNING') <> '1';
  if Result and RegQueryStringValue(HKCU, 'Software\Meditech\Apps\MeditechUpdater', 'Version', Installed) then
    if StrToVersion(Installed, Have) and StrToVersion('{#BundledUpdaterVersion}', Bundled) then
      Result := ComparePackedVersion(Have, Bundled) < 0;
end;
