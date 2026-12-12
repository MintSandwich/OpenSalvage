# Rollback / fault-injection test for the partition-table restore (see tests\tools\restore-fault-test.cs).
# Works on copies under tests\out\rollback only; never opens a device.
param([string]$Image = (Join-Path $PSScriptRoot 'images\cleaned-fat32.img'))
$ErrorActionPreference = 'Stop'
if (-not $env:DOTNET_ROOT) { $env:DOTNET_ROOT = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet' }
$dotnet = Join-Path $env:DOTNET_ROOT 'dotnet.exe'
$tool = Join-Path $PSScriptRoot 'tools\restore-fault-test.cs'
$work = Join-Path $PSScriptRoot 'out\rollback'
New-Item -ItemType Directory -Force $work | Out-Null
$o = & $dotnet run $tool -- (Resolve-Path $Image).Path $work 2>&1
$code = $LASTEXITCODE
$o | ForEach-Object { Write-Output "$_" }
exit $code
