# Creates deterministic test files in tests\data and writes tests\data-manifest.csv (RelativePath,Size,SHA256).
# No admin rights needed.
$ErrorActionPreference = 'Stop'
$root = Join-Path $PSScriptRoot 'data'
if (Test-Path $root) { Remove-Item $root -Recurse -Force }
New-Item -ItemType Directory -Force $root | Out-Null

function New-RandomFile([string]$rel, [long]$size, [int]$seed) {
    $path = Join-Path $root $rel
    New-Item -ItemType Directory -Force (Split-Path $path) | Out-Null
    $rng = [System.Random]::new($seed)
    $buf = [byte[]]::new($size)
    $rng.NextBytes($buf)
    [IO.File]::WriteAllBytes($path, $buf)
}
function New-TextFile([string]$rel, [int]$lines, [string]$word) {
    $path = Join-Path $root $rel
    New-Item -ItemType Directory -Force (Split-Path $path) | Out-Null
    $sb = [Text.StringBuilder]::new()
    for ($i = 1; $i -le $lines; $i++) { [void]$sb.AppendLine("$word line $i of $lines - The quick brown fox jumps over the lazy dog. $([guid]::new($i,0,0,0,0,0,0,0,0,0,0))") }
    [IO.File]::WriteAllText($path, $sb.ToString(), [Text.UTF8Encoding]::new($false))
}

New-TextFile 'docs\report.txt' 150 'report'
New-TextFile 'docs\notes.md' 3 'notes'                                   # small -> NTFS resident data
New-TextFile 'docs\Résumé – final versión (2).txt' 40 'resume'           # unicode long name
New-TextFile 'deep\level1\level2\level3\nested.txt' 20 'nested'
New-TextFile 'compressed\big-text.log' 12000 'compressible'              # NTFS-compressed in the image
New-TextFile 'compressed\deleted-compressed.log' 9000 'compressed-and-deleted'
New-RandomFile 'bin\small_5KB.bin' 5120 1
New-RandomFile 'bin\random_1MB.bin' 1048576 2
New-RandomFile 'bin\random_7_3MB.bin' 7654321 3
New-RandomFile 'bin\random_20MB.bin' 20971520 4
New-RandomFile 'todelete\c.bin' 204800 5
New-TextFile 'todelete\a.txt' 30 'todelete-a'
New-TextFile 'todelete\sub folder\inner file with a long name.txt' 25 'inner'

# Real-format media from Windows itself (small ones only)
$jpgs = Get-ChildItem 'C:\Windows\Web' -Recurse -Include *.jpg -ErrorAction SilentlyContinue | Where-Object Length -lt 3MB | Select-Object -First 4
$i = 0; foreach ($f in $jpgs) { $i++; $dst = if ($i -eq 4) { Join-Path $root "todelete\photo$i.jpg" } else { Join-Path $root "photos\photo$i.jpg" }; New-Item -ItemType Directory -Force (Split-Path $dst) | Out-Null; Copy-Item $f.FullName $dst }
$pngs = Get-ChildItem 'C:\Windows\Web','C:\Windows\SystemResources' -Recurse -Include *.png -ErrorAction SilentlyContinue | Where-Object Length -gt 20KB | Where-Object Length -lt 2MB | Select-Object -First 2
$i = 0; foreach ($f in $pngs) { $i++; New-Item -ItemType Directory -Force (Join-Path $root 'photos') | Out-Null; Copy-Item $f.FullName (Join-Path $root "photos\image$i.png") }
$wavs = Get-ChildItem 'C:\Windows\Media' -Filter *.wav -ErrorAction SilentlyContinue | Where-Object Length -gt 50KB | Select-Object -First 3
$i = 0; foreach ($f in $wavs) { $i++; New-Item -ItemType Directory -Force (Join-Path $root 'music') | Out-Null; Copy-Item $f.FullName (Join-Path $root "music\sound$i.wav") }
New-Item -ItemType Directory -Force (Join-Path $root 'program') | Out-Null
Copy-Item 'C:\Windows\System32\notepad.exe' (Join-Path $root 'program\notepad.exe') -ErrorAction SilentlyContinue
# A real ZIP
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory((Join-Path $root 'docs'), (Join-Path $PSScriptRoot 'docs.zip'))
Move-Item (Join-Path $PSScriptRoot 'docs.zip') (Join-Path $root 'archive\docs.zip') -ErrorAction SilentlyContinue
if (-not (Test-Path (Join-Path $root 'archive\docs.zip'))) { New-Item -ItemType Directory -Force (Join-Path $root 'archive') | Out-Null; Move-Item (Join-Path $PSScriptRoot 'docs.zip') (Join-Path $root 'archive\docs.zip') }

$rows = Get-ChildItem $root -Recurse -File | ForEach-Object {
    [pscustomobject]@{ RelativePath = $_.FullName.Substring($root.Length + 1); Size = $_.Length; SHA256 = (Get-FileHash $_.FullName -Algorithm SHA256).Hash }
}
$rows | Export-Csv (Join-Path $PSScriptRoot 'data-manifest.csv') -NoTypeInformation -Encoding UTF8
"{0} files, {1:N1} MB" -f $rows.Count, (($rows | Measure-Object Size -Sum).Sum / 1MB)
