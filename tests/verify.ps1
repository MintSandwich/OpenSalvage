# End-to-end check: recover everything from a test image with the CLI, then compare SHA-256 of every original test file.
param(
    [Parameter(Mandatory)] [string]$Image,
    [string]$Cli = '',
    [switch]$Deep,
    [string[]]$ExtraArgs = @()
)
$ErrorActionPreference = 'Stop'
if (-not $Cli) { $Cli = Join-Path $PSScriptRoot '..\src\OpenSalvage.Cli\bin\Release\net10.0-windows\OpenSalvageCli.exe' }
$name = [IO.Path]::GetFileNameWithoutExtension($Image)
$out = Join-Path $PSScriptRoot "out\$name$(if ($Deep) { '-deep' })"
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
New-Item -ItemType Directory -Force $out | Out-Null

$args2 = @('recover', $Image, '--out', $out) + $(if ($Deep) { @('--deep') } else { @() }) + $ExtraArgs
$sw = [Diagnostics.Stopwatch]::StartNew()
$p = Start-Process -FilePath $Cli -ArgumentList ($args2 | ForEach-Object { '"' + $_ + '"' }) -NoNewWindow -Wait -PassThru `
    -RedirectStandardOutput "$out.stdout.txt" -RedirectStandardError "$out.stderr.txt"
$exit = $p.ExitCode
$sw.Stop()

$manifest = Import-Csv (Join-Path $PSScriptRoot 'data-manifest.csv')
$files = Get-ChildItem $out -Recurse -File | Where-Object { $_.Name -notlike 'OpenSalvage-report-*' -and $_.Name -ne '_cli-output.txt' }
$byHash = @{}
foreach ($f in $files) { $h = (Get-FileHash $f.FullName -Algorithm SHA256).Hash; if (-not $byHash.ContainsKey($h)) { $byHash[$h] = $f.FullName } }

$ok = 0; $okContent = 0; $bad = @()
foreach ($m in $manifest) {
    $cands = $files | Where-Object { $_.FullName.EndsWith('\' + $m.RelativePath, [StringComparison]::OrdinalIgnoreCase) }
    $match = $cands | Where-Object { (Get-FileHash $_.FullName -Algorithm SHA256).Hash -eq $m.SHA256 }
    if ($match) { $ok++ }
    elseif ($byHash.ContainsKey($m.SHA256)) { $okContent++ }
    else { $bad += "$($m.RelativePath) [$(if ($cands) { 'found by name but content differs' } else { 'not found' })]" }
}
"{0}{1}: exit={2} time={3:N1}s recoveredFiles={4} | exact(name+content)={5} contentOnly={6} missing/bad={7} of {8}" -f $name, $(if ($Deep) { ' (deep)' }), $exit, $sw.Elapsed.TotalSeconds, $files.Count, $ok, $okContent, $bad.Count, $manifest.Count
$bad | ForEach-Object { "   MISS: $_" }
