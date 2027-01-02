# Canonical Eva test-suite runner.
#
# Redirects the test process's temp root into the gitignored artifacts/ dir
# (<repo>\artifacts\test-tmp) BEFORE launching dotnet test. Path.GetTempPath()
# honors TEMP/TMP per process, so every rig's temp vault, git objects, SQLite
# files and TempDirectory fixtures land there — no test-code changes.
#
# Why: Windows Defender real-time protection scans every file written, and a
# single Defender exclusion on the artifacts/ dir then covers all of it:
#   Add-MpPreference -ExclusionPath "C:\bt\src\github\feifel\Eva\artifacts"
# (admin PowerShell). The production vault (Eva-Data) is NOT excluded — live
# app writes stay scanned.
#
# Usage:
#   powershell -ExecutionPolicy Bypass -File tests\run-suite.ps1
#   powershell -ExecutionPolicy Bypass -File tests\run-suite.ps1 -Filter "FullyQualifiedName~RequestApiTests"
#   powershell -ExecutionPolicy Bypass -File tests\run-suite.ps1 -ArtifactsPath artifacts\run -NoBuild
param(
    [string]$ArtifactsPath = "artifacts/run",
    [string]$Filter = "",
    [switch]$NoBuild,
    [switch]$Trx
)

$repoRoot = Split-Path -Parent $PSScriptRoot
$testTemp = Join-Path $repoRoot "artifacts\test-tmp"
New-Item -ItemType Directory -Force -Path $testTemp | Out-Null

$env:TEMP = $testTemp
$env:TMP = $testTemp

$proj = Join-Path $repoRoot "tests\Eva.Tests\Eva.Tests.csproj"
$testArgs = @("test", $proj, "--artifacts-path", $ArtifactsPath, "--nologo")
if ($Filter) { $testArgs += @("--filter", $Filter) }
if ($NoBuild) { $testArgs += "--no-build" }
if ($Trx) {
    # Per-test timings for profiling: RELATIVE LogFileName -> tests\Eva.Tests\TestResults\
    # (gitignored). VSTest mangles absolute LogFileName paths (writes "True" instead).
    $testArgs += @("--logger", "trx;LogFileName=suite-now.trx")
    Write-Output "trx: tests\Eva.Tests\TestResults\suite-now.trx"
}

Write-Host "test temp root: $testTemp"
dotnet @testArgs
exit $LASTEXITCODE