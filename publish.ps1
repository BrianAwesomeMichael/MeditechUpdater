<#
Publishes a program's installer to the 201 server, signed, so Meditech Updater installs it on every PC
that has the program (within ~6 hours of being on the office network or VPN, once the program is idle).

  .\publish.ps1 -App MeditechSync -Installer ..\MeditechSync\dist\installer\MeditechSync-Setup-0.2.0.exe
  .\publish.ps1 -App MeditechSync -Installer <setup.exe> -Notes "Fixes the sign-in loop"
  .\publish.ps1 -App MeditechSync -Installer <setup.exe> -Pilot "ART-PC-04,ART-PC-07"   # only these PCs for now

Change who gets what's already published (nothing is uploaded):
  .\publish.ps1 -App MeditechSync -SetRollout all       # pilot went fine: everyone
  .\publish.ps1 -App MeditechSync -SetRollout paused    # stop offering it (PCs that have it keep it)

- -App is the program's id: the name it registers under HKCU\Software\Meditech\Apps\<App>.
- -Version defaults to the installer's version. PCs only install a version newer than theirs, so to undo a
  bad version, publish a newer number built from the good code.
- -InstallArgs are what the updater runs the installer with (default: /VERYSILENT /SUPPRESSMSGBOXES /NORESTART).
- The installer is signed with the key in $env:MEDITECH_SIGNING_KEY, or -KeyFile, or
  %USERPROFILE%\MeditechSync-signing\update-signing-key.pem. Keep that file private and backed up: anyone
  with it can push a program to every PC, and without it PCs can't be updated.
- Also puts the installer at apps\<App>\<App>-Setup.exe for new PCs:
  http://192.168.1.201/Meditech/updates/apps/<App>/<App>-Setup.exe
#>
[CmdletBinding(DefaultParameterSetName = 'Publish')]
param(
    [Parameter(Mandatory = $true)][ValidatePattern('^[A-Za-z0-9_.-]+$')][string]$App,
    [Parameter(ParameterSetName = 'Publish', Mandatory = $true)][string]$Installer,
    [Parameter(ParameterSetName = 'Publish')][string]$Version,
    [Parameter(ParameterSetName = 'Publish')][string]$Notes = "",
    [Parameter(ParameterSetName = 'Publish')][string]$Pilot,
    [Parameter(ParameterSetName = 'Publish')][string]$InstallArgs = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART",
    [Parameter(ParameterSetName = 'Rollout', Mandatory = $true)][ValidateSet('all', 'pilot', 'paused')][string]$SetRollout,
    [string]$ServerFolder = $(if ($env:MEDITECH_UPDATES) { $env:MEDITECH_UPDATES } else { 'J:\htdocs\Meditech\updates' }),
    [string]$KeyFile = $(if ($env:MEDITECH_SIGNING_KEY) { $env:MEDITECH_SIGNING_KEY } else { "$HOME\MeditechSync-signing\update-signing-key.pem" })
)
$ErrorActionPreference = 'Stop'
$dir = Join-Path $ServerFolder "apps\$App"
$latestPath = Join-Path $dir 'latest.json'
$utf8 = New-Object System.Text.UTF8Encoding $false

function Save-Latest($latest) {
    $tmp = "$latestPath.tmp"
    [IO.File]::WriteAllText($tmp, ($latest | ConvertTo-Json -Depth 5), $utf8)
    Move-Item $tmp $latestPath -Force   # PCs see the old or the new file, never half of one
}

# ---- only change the rollout --------------------------------------------------------------------------
if ($PSCmdlet.ParameterSetName -eq 'Rollout') {
    if (-not (Test-Path $latestPath)) { throw "$App isn't published ($latestPath doesn't exist)." }
    $latest = Get-Content $latestPath -Raw | ConvertFrom-Json
    $latest.rollout = $SetRollout
    Save-Latest $latest
    Write-Host "$App $($latest.version): rollout is now '$SetRollout'."
    return
}

# ---- publish --------------------------------------------------------------------------------------------
if (-not (Test-Path $Installer)) { throw "No installer at $Installer." }
$Installer = (Resolve-Path $Installer).Path
if (-not (Test-Path $KeyFile)) { throw "No signing key at $KeyFile (set MEDITECH_SIGNING_KEY or pass -KeyFile)." }
if (-not (Test-Path $ServerFolder)) { throw "Can't reach the server folder $ServerFolder (pass -ServerFolder or set MEDITECH_UPDATES)." }

if (-not $Version) { $Version = ((Get-Item $Installer).VersionInfo.ProductVersion -split '[+ ]')[0] }
$Version = ([version]$Version).ToString(3)
if (Test-Path $latestPath) {
    $old = Get-Content $latestPath -Raw | ConvertFrom-Json
    if ([version]$Version -le [version]$old.version) { throw "$App $Version isn't newer than the published $($old.version)." }
}

# Signed by the updater itself, so a key it doesn't trust can't be used by mistake.
$signer = Join-Path $PSScriptRoot 'dist\app\MeditechUpdater.exe'
if (-not (Test-Path $signer)) { throw "Build the updater first (.\build.ps1): $signer is used to sign." }
$sigJson = Join-Path $env:TEMP "meditech-sign-$PID.json"
# Run from a local copy: started from a network drive (Z:), Windows stops to ask "Do you want to run this file?".
$localSigner = Join-Path $env:TEMP "meditech-signer-$PID.exe"
Copy-Item $signer $localSigner -Force
try {
    $p = Start-Process $localSigner -ArgumentList '--sign', $App, "`"$Installer`"", $Version, "`"$KeyFile`"", "`"$sigJson`"" -Wait -PassThru
    if ($p.ExitCode -eq 3) { throw "$KeyFile isn't the key PCs trust (Signing.PublicKey in MeditechUpdater)." }
    if ($p.ExitCode -ne 0) { throw "Signing failed (exit $($p.ExitCode))." }
}
finally { Remove-Item $localSigner -ErrorAction SilentlyContinue }
$sig = Get-Content $sigJson -Raw | ConvertFrom-Json
Remove-Item $sigJson

New-Item -ItemType Directory -Force $dir | Out-Null
$file = "$App-$Version-Setup.exe"
Copy-Item $Installer (Join-Path $dir $file) -Force               # the installer first, then the pointer to it
$stable = Join-Path $dir "$App-Setup.exe"
Copy-Item $Installer "$stable.tmp" -Force
Move-Item "$stable.tmp" $stable -Force

$pilotList = @()
if ($Pilot) { $pilotList = @($Pilot -split '[,; ]+' | Where-Object { $_ }) }
Save-Latest ([ordered]@{
    app       = $App
    rollout   = $(if ($pilotList.Count -gt 0) { 'pilot' } else { 'all' })
    pilot     = $pilotList
    version   = $sig.version
    file      = $file
    size      = $sig.size
    sha256    = $sig.sha256
    signature = $sig.signature
    args      = $InstallArgs
    notes     = $Notes
    published = (Get-Date).ToString('s')
})

# Keep the last 3 versions' installers.
Get-ChildItem $dir -Filter "$App-*-Setup.exe" |
    Sort-Object { [version](($_.Name -replace "^$([regex]::Escape($App))-", '') -replace '-Setup\.exe$', '') } -Descending |
    Select-Object -Skip 3 | Remove-Item -Force

Write-Host "Published $App $($sig.version) ($([math]::Round($sig.size / 1MB, 1)) MB), rollout: $(if ($pilotList) { 'pilot ' + ($pilotList -join ', ') } else { 'all' })"
Write-Host "Installer for new PCs: http://192.168.1.201/Meditech/updates/apps/$App/$App-Setup.exe"
Write-Host "Who has what:          http://192.168.1.201/Meditech/updates/"
