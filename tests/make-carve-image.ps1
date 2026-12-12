# Builds tests\images\carve-test.img: carvable test files at sector-aligned offsets separated by random junk / zero gaps.
$ErrorActionPreference = 'Stop'
$data = Join-Path $PSScriptRoot 'data'
$outDir = Join-Path $PSScriptRoot 'images'
New-Item -ItemType Directory -Force $outDir | Out-Null
$img = Join-Path $outDir 'carve-test.img'
$files = Get-ChildItem $data -Recurse -File | Where-Object { $_.Extension -in '.jpg', '.png', '.wav', '.exe', '.zip', '.bin' } | Sort-Object FullName
$rng = [System.Random]::new(12345)
$fs = [IO.File]::Create($img)
try {
    $junk = [byte[]]::new(65536); $rng.NextBytes($junk); $fs.Write($junk, 0, $junk.Length)
    $layout = foreach ($f in $files) {
        $off = $fs.Position
        $bytes = [IO.File]::ReadAllBytes($f.FullName)
        $fs.Write($bytes, 0, $bytes.Length)
        $pad = (512 - ($fs.Position % 512)) % 512
        # tail of the last sector + gap: random junk or zeros
        $gapSectors = $rng.Next(0, 64)
        $gap = [byte[]]::new($pad + $gapSectors * 512)
        if ($rng.Next(2) -eq 0) { $rng.NextBytes($gap) }
        $fs.Write($gap, 0, $gap.Length)
        [pscustomobject]@{ File = $f.FullName.Substring($data.Length + 1); Offset = $off; Size = $bytes.Length }
    }
    $junk = [byte[]]::new(1MB); $rng.NextBytes($junk); $fs.Write($junk, 0, $junk.Length)
} finally { $fs.Dispose() }
$layout | Format-Table -AutoSize | Out-String -Width 200
"Image: $img ($((Get-Item $img).Length) bytes)"
