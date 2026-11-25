# Builds the installer: publishes the GUI and the CLI into dist\stage, then compiles installer\edm.iss with Inno Setup.
# Does not touch the running app or app\. Output: dist\EasyDownloadManager-Setup-<Version>.exe
# The version comes from Directory.Build.props. Usage: pwsh -NoProfile -File tools/package.ps1 [-ExpectVersion 1.0.0]
# -ExpectVersion (the release tag without the v) makes the script fail when it differs from Directory.Build.props.
param([string]$ExpectVersion)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$Version = ([xml](Get-Content (Join-Path $root 'Directory.Build.props'))).Project.PropertyGroup.Version
if ($ExpectVersion -and $ExpectVersion -ne $Version) { throw "tag version $ExpectVersion does not match Directory.Build.props $Version" }
$dist = Join-Path $root 'dist'
$stage = Join-Path $dist 'stage'
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force $stage | Out-Null

# The CLI goes last: it is published ReadyToRun, and its precompiled Core.dll must be the copy left in the folder.
foreach ($project in 'src\EDM.App', 'src\EDM.Cli') {
    dotnet publish (Join-Path $root $project) -c Release -o $stage --no-self-contained
    if ($LASTEXITCODE -ne 0) { throw "publish failed: $project" }
}
Copy-Item (Join-Path $root 'extension') (Join-Path $stage 'extension') -Recurse

$iscc = (Get-Command iscc -ErrorAction SilentlyContinue)?.Source
if (-not $iscc) { $iscc = @("$env:ProgramFiles\Inno Setup 7\ISCC.exe", "$env:LOCALAPPDATA\Programs\Inno Setup 7\ISCC.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1 }
if (-not $iscc) { throw 'Inno Setup 7 not found (winget install JRSoftware.InnoSetup.7)' }

& $iscc "/DAppVersion=$Version" "/DStageDir=$stage" "/O$dist" (Join-Path $root 'installer\edm.iss')
if ($LASTEXITCODE -ne 0) { throw 'iscc failed' }
Write-Output "OK $(Join-Path $dist "EasyDownloadManager-Setup-$Version.exe")"
