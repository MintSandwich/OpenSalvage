# Builds tests\images\cleaned-fat32.img: a 160 MiB MBR + FAT32 image with every file of data-manifest.csv, with the first and
# last 1 MiB zeroed (what `diskpart clean` does). Needs no admin rights.
# With -TwoPart builds tests\images\cleaned-2part.img instead: 132 MiB, two 64 MiB FAT32 partitions (1-sector clusters) at 1 MiB and 66 MiB.
param([switch]$TwoPart)
$ErrorActionPreference = 'Stop'
$dotnet = 'dotnet'
foreach ($root in @($env:DOTNET_ROOT, "$env:LOCALAPPDATA\Microsoft\dotnet")) {
    if ($root -and (Test-Path "$root\dotnet.exe")) { $dotnet = "$root\dotnet.exe"; break }
}
$out = Join-Path $PSScriptRoot $(if ($TwoPart) { 'images\cleaned-2part.img' } else { 'images\cleaned-fat32.img' })
New-Item -ItemType Directory -Force (Split-Path $out) | Out-Null
$extra = @(); if ($TwoPart) { $extra = @('2part') }
& $dotnet run (Join-Path $PSScriptRoot 'tools\make-cleaned-image.cs') -- $PSScriptRoot $out @extra
if ($LASTEXITCODE -ne 0) { throw "generator failed ($LASTEXITCODE)" }
