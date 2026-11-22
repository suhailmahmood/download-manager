# Stops the running app, publishes the GUI and the CLI into one folder, app\ (Release), and launches the new build in the background (tray, `--background`).
# The folder is emptied first, so nothing from an older build stays. The CLI goes last: it is published ReadyToRun, and its
# precompiled Core.dll must be the copy left in the folder.
# Prints one line on success; on failure prints only the compiler errors.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

Get-Process EasyDownloadManager, edm -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 500

$app = Join-Path $root 'app'
if (Test-Path $app) { Get-ChildItem $app -Force | Remove-Item -Recurse -Force }

foreach ($project in 'src\EDM.App', 'src\EDM.Cli') {
    $out = dotnet publish (Join-Path $root $project) -c Release -o $app --no-self-contained 2>&1
    if ($LASTEXITCODE -ne 0) {
        $out | Where-Object { $_ -match ' error ' } | Select-Object -Unique | ForEach-Object { "$_" }
        Write-Output "FAILED: $project"
        exit 1
    }
}

$proc = Start-Process (Join-Path $root 'app\EasyDownloadManager.exe') -ArgumentList '--background' -PassThru
Start-Sleep -Seconds 2
if ($proc.HasExited) { Write-Output "FAILED: app exited right after launch"; exit 1 }
Write-Output "OK pid $($proc.Id)"
