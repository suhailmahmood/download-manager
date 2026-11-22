# Runs every test suite: the C# engine tests (tests/EDM.Tests), the extension unit tests (background.test.mjs) and the
# extension browser test (browser.test.mjs, which opens Chromium on the secondary monitor).
#   pwsh -NoProfile -File tools/test.ps1 [-Full] [-Only <text>] [-SkipBrowser]
# -Full runs the slow C# tier too; -Only limits the C# run to matching groups; -SkipBrowser leaves out the browser test.
# Each suite prints its own summary; the last line is "ALL SUITES PASS" or the list of failed suites. Exit code 0 or 1.
param([switch]$Full, [string]$Only, [switch]$SkipBrowser)
$root = Split-Path -Parent $PSScriptRoot
$failed = @()

$csArgs = @()
if ($Full) { $csArgs += '--full' }
if ($Only) { $csArgs += '--only', $Only }
Write-Output '== C# tests'
dotnet run -c Release --project (Join-Path $root 'tests\EDM.Tests') -- @csArgs
if ($LASTEXITCODE -ne 0) { $failed += 'C#' }

Write-Output '== extension unit tests'
node (Join-Path $root 'tests\extension\background.test.mjs')
if ($LASTEXITCODE -ne 0) { $failed += 'extension unit' }

if (-not $SkipBrowser) {
    Write-Output '== extension browser test'
    node (Join-Path $root 'tests\extension\browser.test.mjs')
    if ($LASTEXITCODE -ne 0) { $failed += 'extension browser' }
}

if ($failed.Count -eq 0) { Write-Output 'ALL SUITES PASS'; exit 0 }
Write-Output "FAILED SUITES: $($failed -join ', ')"
exit 1
