# Meditech updates

Keeps Meditech's own Windows programs up to date on every PC, from anywhere with internet (no VPN needed).
Each program updates itself from **GitHub Releases** in the private repo
[`BrianAwesomeMichael/MeditechReleases`](https://github.com/BrianAwesomeMichael/MeditechReleases).

| What | Where |
|---|---|
| The update code each program includes | `lib\MeditechUpdate.cs` (+ `lib\MeditechUpdate.targets` to add it) |
| Publishing a version | `publish.ps1` (each program's `publish-update.ps1` calls it) |
| Signing tool | `tools\sign\` (run by `publish.ps1`) |
| Version page + installers for new PCs | `server\updates\` → `J:\htdocs\Meditech\updates\`, http://192.168.1.201/Meditech/updates/ |
| Programs using it | MeditechSync (`..\MeditechSync`), MeditechBackup (`..\_BACKUP_DEV`) |

Not for FarmerJoe: FarmerJoe keeps its own update system (`Z:\_farm\updates`).

Until 0.1.2 this repo was a separate program, Meditech Updater, that updated the others from 201. It's in git
history. MeditechSync 0.2.2's installer removes it from PCs that have it.

## How it works

1. **Publishing** (`publish.ps1`) signs the installer and makes a release tagged `<App>-v<version>` with two files:
   the installer and `release.json` (version, size, SHA-256, signature, install arguments, notes, and who gets it).
2. **Each program checks** a minute after it starts, then every 6 hours (every 30 minutes while GitHub can't be
   reached). It reads its own tags (`<App>-v*`) and the release of each newer one, using a read-only token built into it.
3. **It takes the newest version offered to this PC:** `"rollout": "all"`, or `"pilot"` with this PC's name in
   `"pilot"`. `"paused"` isn't offered.
4. **It checks the signature** in release.json against the public key in `MeditechUpdate.cs`, downloads the
   installer to `%LOCALAPPDATA%\Meditech\Updates\<App>\`, and checks its size and SHA-256.
5. **It waits until the program isn't busy** (the program decides: MeditechSync when nothing syncs and the window is
   closed, MeditechBackup between jobs), then runs the installer silently (`/VERYSILENT /SUPPRESSMSGBOXES /NORESTART`).
   The installer closes the program, installs it and starts it again.
6. **On the next start** it logs whether that worked. A version that didn't install is tried again 6 hours later.
7. **It reports its version to 201** (`api.php?action=checkin`) for the version page, when 201 can be reached.

Everything goes in the program's own log, as lines starting with `Updates:`.

## Security

- **The signing key** (`update-signing-key.pem`, kept out of git) signs every installer. PCs refuse anything else,
  even from the releases repo, so someone who gets into the GitHub account still can't push a program to the PCs.
  **Keep it private and backed up.** Without it, PCs can't be updated: every program would need reinstalling by
  hand with a new key in `UpdateSigning.PublicKey`.
- **The read token** is a fine-grained GitHub token with only *Contents: read* on `MeditechReleases`. It's built into
  every exe, so anyone with a copy of an exe could dig it out and download the installers. It can't see any other
  repo or change anything.
  - It's stored in the exe without its `github_pat_` start, so GitHub's leak scanners don't revoke it by mistake.
  - **If it's revoked or replaced:** put the new one in `releases-read-token.txt` (below) and publish each program.
    PCs whose copy has the old token can be given the new one without reinstalling: `%ProgramData%\Meditech\releases-token.txt`,
    or `HKCU\Software\Meditech\Updates` value `Token`, or the `MEDITECH_RELEASES_TOKEN` environment variable.
- The source stays private: the releases repo only holds installers and release.json.

## Setup on the build PC (once)

1. **GitHub CLI**, signed in to the account that owns the releases repo: `winget install GitHub.cli`, `gh auth login`.
2. **The signing key:** set `MEDITECH_SIGNING_KEY` to its path (User environment variable), or keep it in
   `%USERPROFILE%\MeditechSync-signing\update-signing-key.pem`.
3. **The read token:** save it as `releases-read-token.txt` in the same folder as the signing key. Builds pick it up
   from there (or from `MEDITECH_RELEASES_TOKEN`). Publish scripts refuse to build without it.
4. The .NET 9 SDK and Inno Setup 6 (`winget install JRSoftware.InnoSetup`).

## Publishing

Normally through the program's own script, which bumps the version, builds and calls `publish.ps1`:

```
..\MeditechSync\publish-update.ps1 [-Notes "..."] [-Pilot "ART-PC-04,ART-PC-07"]
..\_BACKUP_DEV\publish-update.ps1 [-Notes "..."]
```

`publish.ps1` itself:

```
.\publish.ps1 -App MeditechSync -Installer <setup.exe>                    # to everyone
.\publish.ps1 -App MeditechSync -Installer <setup.exe> -Pilot "ART-PC-04,ART-PC-07"   # only these PCs
.\publish.ps1 -App MeditechSync -SetRollout all                           # the newest version: everyone
.\publish.ps1 -App MeditechSync -SetRollout paused                        # stop offering it
.\publish.ps1 -App MeditechSync -Published                                # prints the newest published version
```

- **Version:** from the installer file, or `-Version`. PCs only install a newer version than they have.
  To undo a bad version, publish a newer number built from the good code.
- **Kept:** each program's newest 5 releases.
- **201:** it also sends the installer to 201 as `updates\apps\<App>\<App>-Setup.exe` (the link for new PCs) and
  release.json as `latest.json` there (for the version page). It uploads them to `api.php` over the LAN / VPN
  (`-ServerApi` or `MEDITECH_UPDATES_API` to change where), so any PC can publish, not only one that has J:.
  If 201's web page can't be reached it copies to J: instead (`-ServerFolder`), and if that fails too it warns and
  carries on.

## Adding another program

1. **Give it an id** (letters, digits, `.`, `_`, `-`), e.g. `MeditechNotes`.
2. **In its .csproj:** `<Import Project="..\..\MeditechUpdater\lib\MeditechUpdate.targets" />` (this folder must sit
   next to the program's folder, as on `Z:\...\CustomPrograms`).
3. **When it starts:**
   ```csharp
   var update = Meditech.Updates.AppUpdate.Start("MeditechNotes", version,
       isIdle: () => !busy,                 // called every 30 s on a background thread while an update waits
       info: Log.Info, warn: Log.Warn,
       exitApp: null,                       // optional: close tidily; the installer closes it anyway
       whenIdle: "when nothing is open");   // ends "It installs itself ..." in update.Status
   ```
   `update.Status` is a line for a settings page; `update.CheckNow()` checks straight away.
4. **Its Inno Setup installer must:** install per user or to a folder the person can write to (updates run without
   admin); close the running program in `PrepareToInstall`; start it again after a silent install (a `[Run]` entry
   with `Check: WizardSilent`). See `..\MeditechSync\installer\MeditechSync.iss`.
5. **A `publish-update.ps1`** like MeditechSync's, then publish.

## Trying it out

Environment variables for a test copy: `MEDITECH_UPDATE_DATA` (its downloads folder), `MEDITECH_RELEASES_REPO`
(another repo), `MEDITECH_RELEASES_TOKEN` (another token, e.g. `gh auth token`), `MEDITECH_CHECKIN_API`.
Publish with `-Pilot <this PC>` so no one else gets it, and delete the test release afterwards
(`gh release delete <tag> -R BrianAwesomeMichael/MeditechReleases --cleanup-tag`).

## Server (`server\updates\` → `J:\htdocs\Meditech\updates\`)

- `index.php` is the version page. A version is orange where it's older than the published one.
- `api.php?action=checkin` records a program's version; `?action=clients` and `?action=catalog` list them.
- `apps\<App>\` holds `latest.json` and `<App>-Setup.exe`, written by `publish.ps1`.
- `api.php?action=upload&app=<App>` (PUT, body = the installer) and `?action=publish` (POST, body = release.json)
  are how `publish.ps1` sends them. No password: 201 checks the signature against the same public key the PCs use
  (`UPD_PUBLIC_KEY` in `api.php`, must match `UpdateSigning.PublicKey`), refuses a version older than the one it
  has, and only puts an uploaded installer in place when its SHA-256 is the one the signed release.json names.
  Uploads wait in `data\incoming\` and are deleted after 2 hours if nothing publishes them. Every publish and
  refusal is in `data\publish.log`.
- `data\clients.json` holds the check-ins. `data\.htaccess` (`Require all denied`) keeps `data\` off the web.
