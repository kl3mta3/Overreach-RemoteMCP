# Build the Overreach desktop app into a single self-contained .exe.
# Requires the .NET 10 SDK on the build machine only (end users need nothing installed).
#
#   .\scripts\build.ps1                 # build win-x64 into .\dist\win-x64
#   .\scripts\build.ps1 -Runtime win-arm64
#   .\scripts\build.ps1 -SelfTest       # build, then run the isolated integration suite
[CmdletBinding()]
param(
    [ValidateSet('win-x64', 'win-arm64')][string]$Runtime = 'win-x64',
    [switch]$SelfTest
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'src\Overreach\Overreach.csproj'
$out = Join-Path $root "dist\$Runtime"

New-Item -ItemType Directory -Path $out -Force | Out-Null
& dotnet publish $project --configuration Release --runtime $Runtime --self-contained true `
    -p:PublishSingleFile=true -p:PublishTrimmed=false -p:DebugType=None --output $out
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }
Write-Host "Built: $(Join-Path $out 'Overreach.exe')"

if ($SelfTest) {
    $testDir = Join-Path $env:TEMP ("gideon-selftest-" + [guid]::NewGuid().ToString('N'))
    Write-Host "Running self-test in $testDir ..."
    $p = Start-Process (Join-Path $out 'Overreach.exe') `
        -ArgumentList "--self-test --data-dir `"$testDir`"" -Wait -PassThru -NoNewWindow
    Get-Content (Join-Path $testDir 'test-results.txt')
    Remove-Item $testDir -Recurse -Force -ErrorAction SilentlyContinue
    if ($p.ExitCode -ne 0) { throw "Self-test exited $($p.ExitCode)." }
}
