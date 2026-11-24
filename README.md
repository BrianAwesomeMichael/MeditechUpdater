# Meditech Updater

Keeps Meditech's own Windows programs up to date on every PC from one place: the 201 web server.
Programs' installers bundle it, so it arrives with the first program a PC gets.

| What | Where |
|---|---|
| Updater | `dist\app\MeditechUpdater.exe` (native, ~5 MB, no .NET install needed) |
| Its installer | `dist\MeditechUpdater-Setup-<version>.exe` |
| Server | `server\updates\` → `J:\htdocs\Meditech\updates\` |
| Version page | http://192.168.1.201/Meditech/updates/ |
| Source | `src\` (C#, .NET 9, NativeAOT) |

Not for FarmerJoe: FarmerJoe keeps its own update system (`Z:\_farm\updates`).

## How it works

1. **Each program's installer registers the program** under `HKCU\Software\Meditech\Apps\<AppId>`, with
   `Version`, `InstallDir` and `Exe`. It's rewritten on every install, so it always says what's there.
2. **It installs the updater too**, as a ticked option (`installer\BundleUpdater.iss`). The updater installs per
   user in `%LOCALAPPDATA%\Programs\MeditechUpdater` and starts at login (HKCU Run). It registers itself as
   `MeditechUpdater` the same way.
3. **The updater checks the server** a minute after starting, then every 6 hours. If the server can't be
   reached (out of the office, off VPN) it tries again every 30 minutes. It sends
   `api.php?action=check&machine=&user=&apps=MeditechSync:0.2.1;MeditechUpdater:0.1.2`, which is also the PC's
   check-in for the version page.
4. **The server offers newer versions** of programs the PC has, if that program's rollout includes the PC.
5. **The updater checks each offer's signature** with the key built into it, then downloads the installer
   (to `%LOCALAPPDATA%\MeditechUpdater\downloads`) and checks its size and SHA-256.
6. **It waits until the program is idle.** A program can say it's busy with a manual-reset event named
   `Local\Meditech.<AppId>.Idle`, which it keeps set while it's fine to close it. MeditechSync clears it while
   it syncs or its window is open. A program that's not running, or doesn't use the event, counts as idle.
7. **It runs the installer silently**: `/VERYSILENT /SUPPRESSMSGBOXES /NORESTART`, or whatever was published
   with `-InstallArgs`. The installer closes the program, installs it, starts it again and updates the
   registered version. The updater checks that version and checks in again.
8. **Its own update goes last.** It starts its own installer and exits; that installer starts the new copy.

If an install fails, it's retried 6 hours later. Everything is logged in `%LOCALAPPDATA%\MeditechUpdater\logs\`
(kept 30 days).

`MeditechUpdater.exe --check-now` checks straight away: it tells the running copy to, or does one round
itself. Add `--force` to install even into a busy program. The Start menu has no entry for it; MeditechSync's
**Settings → Check for updates** runs this. So can the farm console, on every PC at once.

## Publishing (on the build PC)

```
.\build.ps1                                   # the updater + its installer (after changing it)
.\publish.ps1 -App MeditechSync -Installer <setup.exe>                    # to everyone
.\publish.ps1 -App MeditechSync -Installer <setup.exe> -Pilot "ART-PC-04,ART-PC-07"   # only these PCs
.\publish.ps1 -App MeditechSync -Installer <setup.exe> -Notes "Fixes the sign-in loop"
.\publish.ps1 -App MeditechSync -SetRollout all                           # pilot went fine: everyone
.\publish.ps1 -App MeditechSync -SetRollout paused                        # stop offering it
.\publish.ps1 -App MeditechUpdater -Installer dist\MeditechUpdater-Setup-<version>.exe   # the updater itself
```

- **What publishing does:** signs the installer, puts it in `J:\htdocs\Meditech\updates\apps\<App>\` with
  `latest.json`, and keeps the last 3 versions.
- **Installer for new PCs:** `apps\<App>\<App>-Setup.exe` is always the newest:
  http://192.168.1.201/Meditech/updates/apps/MeditechSync/MeditechSync-Setup.exe
- **Version:** comes from the installer file, or `-Version`. PCs only install a newer version than they have.
  To undo a bad version, publish a newer number built from the good code.
- **MeditechSync:** its `publish-update.ps1` bumps its version, builds and calls this.
- **The signing key:** `$env:MEDITECH_SIGNING_KEY`, or `-KeyFile`, or `%USERPROFILE%\MeditechSync-signing\update-signing-key.pem`.
  - It's the same key MeditechSync's old built-in updater used. Its public half is `Signing.PublicKey`.
  - PCs refuse anything not signed with it, even if someone changes files on the web server (it's plain http).
  - **Keep it private and backed up.** Anyone with it can push a program to every PC. Without it, PCs can't be
    updated: every PC would need the updater reinstalled by hand with a new key.
- **Server folder:** `J:\htdocs\Meditech\updates`, or `$env:MEDITECH_UPDATES`, or `-ServerFolder`.

## Adding another program

1. **Give it an id** (letters, digits, `.`, `_`, `-`), e.g. `MeditechNotes`.
2. **Its Inno Setup installer must:**
   - register it in `[Registry]` (see the top of `installer\BundleUpdater.iss`);
   - close the running program first (e.g. `taskkill` in `PrepareToInstall`, as `MeditechSync.iss` does);
   - start it again after a silent install (a `[Run]` entry without `skipifsilent`);
   - bundle the updater: `#ifdef UpdaterSetup` / `#include "...\BundleUpdater.iss"` / `#endif`, built with
     `ISCC /DUpdaterSetup=<MeditechUpdater-Setup.exe>`.
3. **Install it per user**, or into a folder the person can write to. The updater runs as the person, not as
   admin, so a per-machine installer that needs admin would stop at a UAC prompt.
4. **Optional:** set and clear `Local\Meditech.<AppId>.Idle` (see `MeditechSync\src\Core\UpdaterLink.cs`) if
   it shouldn't be closed while it works.
5. **Publish it** with `publish.ps1 -App <id>`.

## Server (`server\updates\` → `J:\htdocs\Meditech\updates\`)

- `api.php?action=check` returns the offers and records the check-in.
- `api.php?action=clients` lists every PC/user and their program versions.
- `api.php?action=catalog` lists what's published and to whom.
- `index.php` is the version page. A version is orange where it's older than the published one.
- `apps\<App>\` holds `latest.json` and the installers, written by `publish.ps1`.
- `data\clients.json` holds the check-ins. `data\.htaccess` (`Require all denied`) keeps it off the web.

There's no login, like the other services on 201: it's only reachable on the office LAN / VPN. Nothing on the
server is trusted by PCs beyond the signature.

## Trying it out

Set these before starting a test copy:
- `MEDITECHUPDATER_DATA`: its own logs and downloads folder.
- `MEDITECHUPDATER_REGKEY`: its own registry key instead of `Software\Meditech\Apps`.
- `MEDITECHUPDATER_API`: another server.

Publish with `-Pilot <this PC>` so no one else gets it.

Building needs the .NET 9 SDK, Visual Studio's C++ tools (NativeAOT) and Inno Setup 6. `build.ps1` puts
`vswhere.exe` on PATH for the native linker. The csproj pins the runtime to 9.0.23, because the SDK's own
ILCompiler 9.0.14 has a security advisory.
