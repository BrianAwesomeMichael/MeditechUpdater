<#
Builds Meditech Updater:
  dist\app\MeditechUpdater.exe              (native, ~5 MB, no .NET install needed)
  dist\MeditechUpdater-Setup-<version>.exe  (per-user installer; programs' installers bundle this)

  .\build.ps1
  .\build.ps1 -Version 0.2.0     # set <Version> in the csproj first

Needs the .NET 9 SDK, Visual Studio's C++ tools (for the native build) and Inno Setup 6.
To publish it as an update: .\publish.ps1 -App MeditechUpdater -Installer dist\MeditechUpdater-Setup-<version>.exe
#>
param([string]$Version)
$ErrorActionPreference = 'Stop'

$csproj = Join-Path $PSScriptRoot 'src\MeditechUpdater.csproj'
$xml = [IO.File]::ReadAllText($csproj)
if ($Version) {
    $xml = [regex]::Replace($xml, '<Version>[^<]+</Version>', "<Version>$Version</Version>")
    [IO.File]::WriteAllText($csproj, $xml, (New-Object System.Text.UTF8Encoding $false))
}
$Version = [regex]::Match($xml, '<Version>([^<]+)</Version>').Groups[1].Value

# The native linker step looks for vswhere.exe on PATH.
$vsInstaller = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer"
if ((Test-Path $vsInstaller) -and ($env:PATH -notlike "*$vsInstaller*")) { $env:PATH = "$vsInstaller;$env:PATH" }

Push-Location (Join-Path $PSScriptRoot 'src')
try { dotnet publish -c Release -o "$PSScriptRoot\dist\app" }
finally { Pop-Location }
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed (exit $LASTEXITCODE)" }

$iscc = @("${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
          "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw "Inno Setup 6 isn't installed (winget install JRSoftware.InnoSetup)." }
& $iscc /Q "/DAppVersion=$Version" "/DSourceExe=$PSScriptRoot\dist\app\MeditechUpdater.exe" (Join-Path $PSScriptRoot 'installer\MeditechUpdater.iss')
if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed (exit $LASTEXITCODE)." }

$out = Join-Path $PSScriptRoot "dist\MeditechUpdater-Setup-$Version.exe"
Write-Host "Built $out"
$out
