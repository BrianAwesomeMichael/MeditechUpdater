<#
Publishes a Meditech program's installer as a GitHub release, so every PC that has the program installs it.

  .\publish.ps1 -App MeditechSync -Installer <setup.exe>                                  # to everyone
  .\publish.ps1 -App MeditechSync -Installer <setup.exe> -Pilot "ART-PC-04,ART-PC-07"     # only these PCs
  .\publish.ps1 -App MeditechSync -Installer <setup.exe> -Notes "Fixes the sign-in loop"
  .\publish.ps1 -App MeditechSync -SetRollout all          # the newest version: pilot went fine, everyone
  .\publish.ps1 -App MeditechSync -SetRollout paused       # stop offering it (PCs that have it keep it)
  .\publish.ps1 -App MeditechSync -SetRollout pilot -Pilot "ART-PC-04"
  .\publish.ps1 -App MeditechSync -Published               # prints the newest published version

What it does:
  - Signs the installer with the signing key (tools\sign). PCs refuse anything not signed with it.
  - Makes the release "<App>-v<version>" in the private repo BrianAwesomeMichael/MeditechReleases with the
    installer and release.json (version, size, SHA-256, signature, who gets it, install arguments, notes).
  - Keeps that program's newest 5 releases.
  - Sends the installer to 201 for new PCs (http://192.168.1.201/Meditech/updates/apps/<App>/<App>-Setup.exe)
    and release.json for the version page. It uploads them to 201's api.php over the LAN / VPN, so this works
    from any PC; 201 only accepts them with a valid signature. If 201's web page can't be reached it copies to
    J: instead (if this PC has J:), else it warns and carries on.

The version comes from the installer file, or -Version. PCs only install a newer version than they have. To undo
a bad version, publish a newer number built from the good code.

Needs: the GitHub CLI signed in (winget install GitHub.cli; gh auth login), the .NET 9 SDK, and the signing key:
$env:MEDITECH_SIGNING_KEY, or -KeyFile, or %USERPROFILE%\MeditechSync-signing\update-signing-key.pem.
Keep the key private and backed up. Anyone with it can push a program to every PC.
#>
[CmdletBinding(DefaultParameterSetName = 'Publish')]
param(
    [Parameter(Mandatory = $true)][ValidatePattern('^[A-Za-z0-9._-]+$')][string]$App,
    [Parameter(ParameterSetName = 'Publish', Mandatory = $true)][string]$Installer,
    [string]$Version,
    [Parameter(ParameterSetName = 'Publish')][string]$Notes = "",
    [string]$Pilot,
    [Parameter(ParameterSetName = 'Publish')][string]$InstallArgs = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART",
    [Parameter(ParameterSetName = 'Rollout', Mandatory = $true)][ValidateSet('all', 'pilot', 'paused')][string]$SetRollout,
    [Parameter(ParameterSetName = 'Show', Mandatory = $true)][switch]$Published,
    [string]$Repo = $(if ($env:MEDITECH_RELEASES_REPO) { $env:MEDITECH_RELEASES_REPO } else { 'BrianAwesomeMichael/MeditechReleases' }),
    [string]$ServerApi = $(if ($env:MEDITECH_UPDATES_API) { $env:MEDITECH_UPDATES_API } else { 'http://192.168.1.201/Meditech/updates/api.php' }),
    [string]$ServerFolder = $(if ($env:MEDITECH_UPDATES) { $env:MEDITECH_UPDATES } else { 'J:\htdocs\Meditech\updates' }),
    [string]$KeyFile = $(if ($env:MEDITECH_SIGNING_KEY) { $env:MEDITECH_SIGNING_KEY } else { "$HOME\MeditechSync-signing\update-signing-key.pem" }),
    [int]$Keep = 5
)
$ErrorActionPreference = 'Stop'
$utf8 = New-Object System.Text.UTF8Encoding $false

$gh = (Get-Command gh -ErrorAction SilentlyContinue).Source
if (-not $gh) { $gh = @("$env:ProgramFiles\GitHub CLI\gh.exe", "$env:LOCALAPPDATA\Programs\GitHub CLI\gh.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1 }
if (-not $gh) { throw "The GitHub CLI isn't installed (winget install GitHub.cli, then gh auth login)." }
function Invoke-Gh {
    $out = & $gh @args
    if ($LASTEXITCODE -ne 0) { throw "gh $($args -join ' ') failed (exit $LASTEXITCODE)." }
    $out
}

# This program's releases, newest first: @{ Tag; Version }
function Get-Releases {
    $json = Invoke-Gh release list -R $Repo --limit 500 --exclude-drafts --json tagName
    $prefix = "$App-v"
    $list = ($json -join "`n") | ConvertFrom-Json   # PowerShell 5 hands an array over as one object: unwrap it below
    @(@($list) | ForEach-Object { $_ } | ForEach-Object { [string]$_.tagName } |
        Where-Object { $_ -and $_.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase) } |
        ForEach-Object { $v = $null; if ([version]::TryParse($_.Substring($prefix.Length), [ref]$v)) { [pscustomobject]@{ Tag = $_; Version = $v } } } |
        Sort-Object Version -Descending)
}

function Save-Json($obj, $path) { [IO.File]::WriteAllText($path, ($obj | ConvertTo-Json -Depth 5), $utf8) }

# Sends release.json (and the installer) to 201 for the version page and new PCs. Optional.
# Over HTTP first (works from any PC on the LAN / VPN); the J: copy is the fallback.
function Copy-To201($manifest, $installerPath) {
    try { Send-To201 $manifest $installerPath; return }
    catch { Write-Warning "Couldn't upload to 201 (${ServerApi}): $($_.Exception.Message)" }
    if (-not (Test-Path $ServerFolder)) { Write-Warning "Can't reach ${ServerFolder} either: 201's version page and download link aren't updated."; return }
    Write-Host "Copying to $ServerFolder instead."
    Copy-To201Folder $manifest $installerPath
}

# The error message 201 sent back, if it sent one.
function Get-201Error($err) {
    if ($err.ErrorDetails -and $err.ErrorDetails.Message) {
        try { $j = $err.ErrorDetails.Message | ConvertFrom-Json; if ($j.error) { return "201 says: $($j.error)" } } catch { }
    }
    $resp = $err.Exception.Response
    if ($resp) {
        try { $body = (New-Object IO.StreamReader($resp.GetResponseStream())).ReadToEnd(); $j = $body | ConvertFrom-Json; if ($j.error) { return "201 says: $($j.error)" } } catch { }
    }
    $err.Exception.Message
}

function Send-To201($manifest, $installerPath) {
    $old = [Net.ServicePointManager]::Expect100Continue
    [Net.ServicePointManager]::Expect100Continue = $false
    try {
        if ($installerPath) {
            Write-Host "Uploading the installer to 201 ($([math]::Round((Get-Item $installerPath).Length / 1MB, 1)) MB)..."
            try { $up = Invoke-RestMethod -Method Put -Uri "${ServerApi}?action=upload&app=$App" -InFile $installerPath -ContentType 'application/octet-stream' -TimeoutSec 3600 -UseBasicParsing }
            catch { throw (Get-201Error $_) }
            if (-not $up.ok) { throw "201 refused the installer: $($up.error)" }
            if ($up.sha256 -ne $manifest.sha256) { throw "201 received a different file (sha256 $($up.sha256))." }
        }
        $body = $utf8.GetBytes(($manifest | ConvertTo-Json -Depth 5))
        try { $r = Invoke-RestMethod -Method Post -Uri "${ServerApi}?action=publish" -Body $body -ContentType 'application/json; charset=utf-8' -TimeoutSec 120 -UseBasicParsing }
        catch { throw (Get-201Error $_) }
        if (-not $r.ok) { throw "201 refused release.json: $($r.error)" }
        Write-Host "201 updated: $App $($r.version)$(if ($r.installer) { ' with its installer' }), rollout $($r.rollout)."
    }
    finally { [Net.ServicePointManager]::Expect100Continue = $old }
}

function Copy-To201Folder($manifest, $installerPath) {
    try {
        $dir = Join-Path $ServerFolder "apps\$App"
        New-Item -ItemType Directory -Force $dir | Out-Null
        if ($installerPath) {
            $stable = Join-Path $dir "$App-Setup.exe"
            Copy-Item $installerPath "$stable.tmp" -Force
            Move-Item "$stable.tmp" $stable -Force
            Get-ChildItem $dir -Filter "$App-*-Setup.exe" | Remove-Item -Force   # left by the old 201 updater
        }
        $copy = [ordered]@{}; $manifest.PSObject.Properties | ForEach-Object { $copy[$_.Name] = $_.Value }
        $copy.file = "$App-Setup.exe"
        Save-Json $copy (Join-Path $dir 'latest.json.tmp')
        Move-Item (Join-Path $dir 'latest.json.tmp') (Join-Path $dir 'latest.json') -Force
    }
    catch { Write-Warning "Couldn't update 201 (${ServerFolder}): $($_.Exception.Message)" }
}

$pilotList = @()
if ($Pilot) { $pilotList = @($Pilot -split '[,; ]+' | Where-Object { $_ }) }

# ---- the newest published version -----------------------------------------------------------------------
if ($PSCmdlet.ParameterSetName -eq 'Show') {
    $r = Get-Releases | Select-Object -First 1
    if ($r) { $r.Version.ToString(3) }
    return
}

# ---- only change who gets it -----------------------------------------------------------------------------
if ($PSCmdlet.ParameterSetName -eq 'Rollout') {
    $all = Get-Releases
    if (-not $all) { throw "$App has no releases in $Repo." }
    $rel = if ($Version) { $all | Where-Object { $_.Version -eq [version]$Version } | Select-Object -First 1 } else { $all[0] }
    if (-not $rel) { throw "$App $Version isn't published." }
    $tmp = Join-Path $env:TEMP "meditech-rollout-$PID"
    New-Item -ItemType Directory -Force $tmp | Out-Null
    try {
        Invoke-Gh release download $rel.Tag -R $Repo -p release.json -D $tmp --clobber | Out-Null
        $m = Get-Content (Join-Path $tmp 'release.json') -Raw | ConvertFrom-Json
        $m.rollout = $SetRollout
        if ($Pilot) { $m.pilot = $pilotList }
        if ($SetRollout -eq 'pilot' -and @($m.pilot).Count -eq 0) { throw "Pilot needs -Pilot with the PC names." }
        Save-Json $m (Join-Path $tmp 'release.json')
        Invoke-Gh release upload $rel.Tag (Join-Path $tmp 'release.json') -R $Repo --clobber | Out-Null
        if ($rel -eq $all[0]) { Copy-To201 $m $null }
    }
    finally { Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue }
    Write-Host "$App $($rel.Version.ToString(3)): rollout is now '$SetRollout'$(if ($SetRollout -eq 'pilot') { ' (' + (@($m.pilot) -join ', ') + ')' })."
    return
}

# ---- publish ---------------------------------------------------------------------------------------------
if (-not (Test-Path $Installer)) { throw "No installer at $Installer." }
$Installer = (Resolve-Path $Installer).Path
if (-not (Test-Path $KeyFile)) { throw "No signing key at $KeyFile (set MEDITECH_SIGNING_KEY or pass -KeyFile)." }
if (-not $Version) { $Version = ((Get-Item $Installer).VersionInfo.ProductVersion -split '[+ ]')[0] }
$Version = ([version]$Version).ToString(3)
$existing = Get-Releases
if ($existing -and [version]$Version -le $existing[0].Version) { throw "$App $Version isn't newer than the published $($existing[0].Version.ToString(3))." }

$tmp = Join-Path $env:TEMP "meditech-publish-$PID"
New-Item -ItemType Directory -Force $tmp | Out-Null
try {
    # Sign. tools\sign refuses a key PCs don't trust.
    $sigJson = Join-Path $tmp 'sig.json'
    & dotnet run --project (Join-Path $PSScriptRoot 'tools\sign\MeditechSign.csproj') -c Release -v q -- $App $Installer $Version $KeyFile $sigJson
    if ($LASTEXITCODE -eq 3) { throw "$KeyFile isn't the key PCs trust (UpdateSigning.PublicKey in lib\MeditechUpdate.cs)." }
    if ($LASTEXITCODE -ne 0) { throw "Signing failed (exit $LASTEXITCODE)." }
    $sig = Get-Content $sigJson -Raw | ConvertFrom-Json

    $file = "$App-$Version-Setup.exe"
    Copy-Item $Installer (Join-Path $tmp $file)
    $manifest = [pscustomobject][ordered]@{
        app       = $App
        version   = $sig.version
        file      = $file
        size      = $sig.size
        sha256    = $sig.sha256
        signature = $sig.signature
        args      = $InstallArgs
        rollout   = $(if ($pilotList.Count -gt 0) { 'pilot' } else { 'all' })
        pilot     = $pilotList
        notes     = $Notes
        published = (Get-Date).ToString('s')
    }
    Save-Json $manifest (Join-Path $tmp 'release.json')

    $tag = "$App-v$Version"
    $body = if ($Notes) { $Notes } else { "$App $Version" }
    if ($pilotList) { $body += "`n`nPilot: $($pilotList -join ', ')" }
    Invoke-Gh release create $tag (Join-Path $tmp $file) (Join-Path $tmp 'release.json') -R $Repo --title "$App $Version" --notes $body | Out-Null
    Copy-To201 $manifest $Installer

    # Keep the newest $Keep releases of this program.
    Get-Releases | Select-Object -Skip $Keep | ForEach-Object {
        Invoke-Gh release delete $_.Tag -R $Repo --yes --cleanup-tag | Out-Null
        Write-Host "Removed the old release $($_.Tag)"
    }
}
finally { Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue }

Write-Host "Published $App $Version ($([math]::Round($sig.size / 1MB, 1)) MB), rollout: $(if ($pilotList) { 'pilot ' + ($pilotList -join ', ') } else { 'everyone' })"
Write-Host "Release:               https://github.com/$Repo/releases/tag/$App-v$Version"
Write-Host "Installer for new PCs: http://192.168.1.201/Meditech/updates/apps/$App/$App-Setup.exe"
Write-Host "Who has what:          http://192.168.1.201/Meditech/updates/"
