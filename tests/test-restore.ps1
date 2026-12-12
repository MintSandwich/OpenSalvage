# End-to-end tests of "restore partition table" (docs\M9-restore-table.md) against COPIES of the test images in tests\out\restore.
# Never touches anything but those copies. One PASS/FAIL line per check; exit code = number of failures.
# Windows PowerShell 5.1. Needs tests\tools\validate-table.cs (independent validator) and tests\images\cleaned-fat32.img / cleaned-2part.img.
param([string]$Cli = '')
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
if (-not $Cli) { $Cli = Join-Path $root 'src\OpenSalvage.Cli\bin\Release\net10.0-windows\OpenSalvageCli.exe' }
if (-not $env:DOTNET_ROOT -or -not (Test-Path "$env:DOTNET_ROOT\dotnet.exe")) { $env:DOTNET_ROOT = "$env:LOCALAPPDATA\Microsoft\dotnet" }
$dotnet = Join-Path $env:DOTNET_ROOT 'dotnet.exe'
$validator = Join-Path $PSScriptRoot 'tools\validate-table.cs'
$verify = Join-Path $PSScriptRoot 'verify.ps1'
$work = Join-Path $PSScriptRoot 'out/restore-work'
$vhdPath = Join-Path $PSScriptRoot 'out/restore.vhd'
$script:fails = 0; $script:passes = 0

Add-Type -TypeDefinition @'
using System; using System.IO; using System.Collections.Generic;
public static class RtUtil {
  public static void FlipByte(string path, long off) {
    using (var f = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) {
      f.Seek(off, SeekOrigin.Begin); int b = f.ReadByte(); f.Seek(off, SeekOrigin.Begin); f.WriteByte((byte)(b ^ 0xFF)); }
  }
  // returns {differing bytes inside the allowed ranges, differing bytes outside, length mismatch (0/1)}; ranges = start0,end0,start1,end1,...
  public static long[] Diff(string a, string b, long[] ranges) {
    long inside = 0, outside = 0;
    using (var fa = new FileStream(a, FileMode.Open, FileAccess.Read, FileShare.Read))
    using (var fb = new FileStream(b, FileMode.Open, FileAccess.Read, FileShare.Read)) {
      if (fa.Length != fb.Length) return new long[] { 0, 0, 1 };
      var ba = new byte[1 << 20]; var bb = new byte[1 << 20]; long pos = 0;
      while (pos < fa.Length) {
        int n = (int)Math.Min(ba.Length, fa.Length - pos);
        int g = 0; while (g < n) { int r = fa.Read(ba, g, n - g); if (r <= 0) break; g += r; }
        g = 0; while (g < n) { int r = fb.Read(bb, g, n - g); if (r <= 0) break; g += r; }
        for (int i = 0; i < n; i++) if (ba[i] != bb[i]) {
          long p = pos + i; bool ok = false;
          for (int k = 0; k + 1 < ranges.Length; k += 2) if (p >= ranges[k] && p < ranges[k + 1]) { ok = true; break; }
          if (ok) inside++; else outside++;
        }
        pos += n;
      }
    }
    return new long[] { inside, outside, 0 };
  }
}
'@

function Result([string]$name, [bool]$ok, [string]$detail = '') {
    if ($ok) { $script:passes++; "PASS  $name" }
    else { $script:fails++; "FAIL  $name" + $(if ($detail) { "   [$detail]" } else { '' }) }
}
function Refused($r) { $r.Exit -eq 2 -and $r.Text -notmatch "unknown command" }
function Q([string]$s) { if ($s -match '[\s"]') { '"' + $s + '"' } else { $s } }
function Invoke-Proc([string]$exe, [string[]]$argList) {
    $o = [IO.Path]::GetTempFileName(); $e = [IO.Path]::GetTempFileName()
    try {
        $p = Start-Process -FilePath $exe -ArgumentList (($argList | ForEach-Object { Q $_ }) -join ' ') -NoNewWindow -Wait -PassThru -RedirectStandardOutput $o -RedirectStandardError $e
        $text = (Get-Content $o -Raw -ErrorAction SilentlyContinue) + "`n" + (Get-Content $e -Raw -ErrorAction SilentlyContinue)
        return [pscustomobject]@{ Exit = $p.ExitCode; Text = $text }
    } finally { Remove-Item $o, $e -Force -ErrorAction SilentlyContinue }
}
function Run-Cli([string[]]$a) { Invoke-Proc $Cli $a }
function Run-Validate([string]$img, [string[]]$extra = @()) { Invoke-Proc $dotnet (@('run', $validator, '--', $img) + $extra) }
function Hash([string]$p) { (Get-FileHash $p -Algorithm SHA256).Hash }
function Short([string]$t) { ($t -replace '\s+', ' ').Trim(); }
function Tail([object]$r) { $t = Short $r.Text; if ($t.Length -gt 300) { $t.Substring(0, 300) + '...' } else { $t } }
function New-Copy([string]$src, [string]$name) { $d = Join-Path $work $name; Copy-Item $src $d -Force; $d }
function Verify24([string]$img) {
    $line = (& $verify -Image $img -Cli $Cli | Out-String)
    if ($line -match 'exact\(name\+content\)=(\d+).*of (\d+)') { return [pscustomobject]@{ Ok = ([int]$Matches[1] -eq 24 -and [int]$Matches[2] -eq 24); Line = (Short $line) } }
    [pscustomobject]@{ Ok = $false; Line = (Short $line) }
}
function Fat32VolumeBytes([string]$img, [long]$offset) {
    $fs = [IO.File]::OpenRead($img); try { $b = New-Object byte[] 512; [void]$fs.Seek($offset, 'Begin'); [void]$fs.Read($b, 0, 512) } finally { $fs.Dispose() }
    [long][BitConverter]::ToUInt32($b, 32) * [BitConverter]::ToUInt16($b, 11)
}
function Section([string]$title, [scriptblock]$body) {
    ''; "== $title"
    try { & $body } catch { Result "${title}: unexpected error" $false $_.Exception.Message }
}

if (-not (Test-Path $Cli)) { "FAIL  CLI not found: $Cli (build the solution in Release first)"; "SUMMARY: 0 passed, 1 failed"; exit 1 }
$clean = Join-Path $PSScriptRoot 'images\cleaned-fat32.img'
$twoPart = Join-Path $PSScriptRoot 'images\cleaned-2part.img'
foreach ($need in @($clean, $twoPart, $validator, $verify)) { if (-not (Test-Path $need)) { "FAIL  missing prerequisite: $need"; "SUMMARY: 0 passed, 1 failed"; exit 1 } }
if (Test-Path $work) { Remove-Item $work -Recurse -Force }
New-Item -ItemType Directory -Force $work | Out-Null
$S = 512
$cleanHash = Hash $clean
$cleanLen = (Get-Item $clean).Length
$volBytes = Fat32VolumeBytes $clean 1048576
"Using CLI: $Cli"
"cleaned-fat32.img: length $cleanLen, FAT32 volume $volBytes bytes at 1048576"

function Gpt-Ranges([long]$len) { @(0L, (34L * $S), ($len - 33L * $S), $len) }

# ---------------------------------------------------------------------------------------------------------------- (a) + (b) + (c) + (d) + (f)
Section '(a)-(d),(f) GPT restore on cleaned-fat32 copy' {
    $img = New-Copy $clean 'rt-gpt.img'; $bak = Join-Path $work 'gpt.osptbak'; $orig = Hash $img
    # (a) dry run
    $r = Run-Cli @('restore-table', $img, '--backup', $bak, '--gpt')
    Result '(a) dry run exits 0' ($r.Exit -eq 0) (Tail $r)
    Result '(a) dry run leaves the image byte-identical' ((Hash $img) -eq $orig)
    Result '(a) dry run creates no backup file' (-not (Test-Path $bak))
    Result '(a) dry run prints a plan' ($r.Text.Length -gt 40)
    # (b) apply
    $r = Run-Cli @('restore-table', $img, '--backup', $bak, '--gpt', '--yes')
    Result '(b) GPT apply exits 0' ($r.Exit -eq 0) (Tail $r)
    Result '(b) backup file exists' (Test-Path $bak)
    $restored = Hash $img
    Result '(b) image changed' ($restored -ne $orig)
    $v = Run-Validate $img @('--expect-gpt', '--expect-count', '1', '--expect-entry', "1048576:$($volBytes):basic")
    Result '(b) independent validator accepts the new GPT (1 basic entry at 1 MiB >= volume size)' ($v.Exit -eq 0) (Tail $v)
    $d = [RtUtil]::Diff($clean, $img, [long[]](Gpt-Ranges $cleanLen))
    Result '(b) only LBA 0..33 and the last 33 sectors changed' ($d[2] -eq 0 -and $d[1] -eq 0 -and $d[0] -gt 0) "inside=$($d[0]) outside=$($d[1]) lenMismatch=$($d[2])"
    $r = Run-Cli @('partitions', $img)
    $t = $r.Text
    Result '(b) "partitions" lists it as a table partition (not lost/found)' ($r.Exit -eq 0 -and $t -match 'Partition table:\s*\r?\n\s+\S' -and $t -notmatch 'no partitions found' -and $t -notmatch 'Lost partitions found') (Tail $r)
    $vr = Verify24 $img
    Result '(b) recovery from the restored image gives 24/24 exact' $vr.Ok $vr.Line
    # (f) restore again on the restored image
    $bak2 = Join-Path $work 'gpt-second.osptbak'
    $r = Run-Cli @('restore-table', $img, '--backup', $bak2, '--gpt', '--yes')
    Result '(f) restore-table on an already-restored image is refused (exit 2)' (Refused $r) "exit=$($r.Exit) $(Tail $r)"
    Result '(f) ... image unchanged' ((Hash $img) -eq $restored)
    Result '(f) ... no second backup file written' (-not (Test-Path $bak2))
    # (c) undo
    $r = Run-Cli @('undo-table', $img, '--backup', $bak, '--yes')
    Result '(c) undo-table --yes exits 0' ($r.Exit -eq 0) (Tail $r)
    Result '(c) original SHA-256 restored' ((Hash $img) -eq $orig)
    # (d) second undo
    $r = Run-Cli @('undo-table', $img, '--backup', $bak, '--yes')
    Result '(d) second undo is refused (exit 2)' (Refused $r) "exit=$($r.Exit) $(Tail $r)"
    Result '(d) ... image unchanged' ((Hash $img) -eq $orig)
}

# ---------------------------------------------------------------------------------------------------------------- (e) MBR
Section '(e) MBR restore' {
    $img = New-Copy $clean 'rt-mbr.img'; $bak = Join-Path $work 'mbr.osptbak'; $orig = Hash $img
    $r = Run-Cli @('restore-table', $img, '--backup', $bak, '--mbr', '--yes')
    Result '(e) MBR apply exits 0' ($r.Exit -eq 0) (Tail $r)
    $v = Run-Validate $img @('--expect-mbr', '--expect-count', '1', '--expect-entry', "1048576:$($volBytes):0x0C")
    Result '(e) validator accepts: MBR, 1 record type 0x0C at 1048576' ($v.Exit -eq 0) (Tail $v)
    $d = [RtUtil]::Diff($clean, $img, [long[]]@(0L, 512L))
    Result '(e) only bytes in [0,512) changed' ($d[2] -eq 0 -and $d[1] -eq 0 -and $d[0] -gt 0) "inside=$($d[0]) outside=$($d[1])"
    $vr = Verify24 $img
    Result '(e) recovery gives 24/24 exact' $vr.Ok $vr.Line
    $r = Run-Cli @('undo-table', $img, '--backup', $bak, '--yes')
    Result '(e) undo exits 0' ($r.Exit -eq 0) (Tail $r)
    Result '(e) undo restores the original hash' ((Hash $img) -eq $orig)
}

# ---------------------------------------------------------------------------------------------------------------- (g)
Section '(g) --backup equal to the image path' {
    $img = New-Copy $clean 'rt-selfbackup.img'; $orig = Hash $img
    $r = Run-Cli @('restore-table', $img, '--backup', $img, '--gpt', '--yes')
    Result '(g) refused (exit 2)' (Refused $r) "exit=$($r.Exit) $(Tail $r)"
    Result '(g) image unchanged' ((Hash $img) -eq $orig)
}

# ---------------------------------------------------------------------------------------------------------------- (h)
Section '(h) tampered backup' {
    $img = New-Copy $clean 'rt-tamper.img'; $bak = Join-Path $work 'tamper.osptbak'
    $r = Run-Cli @('restore-table', $img, '--backup', $bak, '--gpt', '--yes')
    Result '(h) setup: restore exits 0' ($r.Exit -eq 0) (Tail $r)
    $restored = Hash $img
    [RtUtil]::FlipByte($bak, [long]((Get-Item $bak).Length / 2))
    $r = Run-Cli @('undo-table', $img, '--backup', $bak, '--yes')
    Result '(h) undo with a one-byte-flipped backup is refused (exit 2)' (Refused $r) "exit=$($r.Exit) $(Tail $r)"
    Result '(h) image unchanged' ((Hash $img) -eq $restored)
}

# ---------------------------------------------------------------------------------------------------------------- (i)
Section '(i) table modified after the restore (--force)' {
    $img = New-Copy $clean 'rt-forced.img'; $bak = Join-Path $work 'forced.osptbak'; $orig = Hash $img
    $r = Run-Cli @('restore-table', $img, '--backup', $bak, '--gpt', '--yes')
    Result '(i) setup: restore exits 0' ($r.Exit -eq 0) (Tail $r)
    [RtUtil]::FlipByte($img, 512 + 60)   # inside the primary GPT header (LBA 1)
    $modified = Hash $img
    $r = Run-Cli @('undo-table', $img, '--backup', $bak, '--yes')
    Result '(i) undo without --force is refused (exit 2)' (Refused $r) "exit=$($r.Exit) $(Tail $r)"
    Result '(i) ... image unchanged' ((Hash $img) -eq $modified)
    $r = Run-Cli @('undo-table', $img, '--backup', $bak, '--yes', '--force')
    Result '(i) undo --force exits 0' ($r.Exit -eq 0) (Tail $r)
    Result '(i) original hash is back' ((Hash $img) -eq $orig)
}

# ---------------------------------------------------------------------------------------------------------------- (j) fixed VHD
function New-FixedVhd([string]$srcImg, [string]$dest) {
    $data = [IO.File]::ReadAllBytes($srcImg)
    $size = [long]$data.Length
    $f = New-Object byte[] 512
    function BE32([byte[]]$b, [int]$o, [uint32]$v) { $b[$o] = ($v -shr 24) -band 255; $b[$o+1] = ($v -shr 16) -band 255; $b[$o+2] = ($v -shr 8) -band 255; $b[$o+3] = $v -band 255 }
    function BE64([byte[]]$b, [int]$o, [uint64]$v) { for ($i = 0; $i -lt 8; $i++) { $b[$o + $i] = [byte](($v -shr (56 - 8 * $i)) -band 255) } }
    [Text.Encoding]::ASCII.GetBytes('conectix').CopyTo($f, 0)
    BE32 $f 8 2; BE32 $f 12 0x00010000
    for ($i = 16; $i -lt 24; $i++) { $f[$i] = 0xFF }
    $ts = [uint32]([DateTime]::UtcNow - [DateTime]::new(2000, 1, 1, 0, 0, 0, [DateTimeKind]::Utc)).TotalSeconds
    BE32 $f 24 $ts
    [Text.Encoding]::ASCII.GetBytes('osal').CopyTo($f, 28); BE32 $f 32 0x00010000; [Text.Encoding]::ASCII.GetBytes('Wi2k').CopyTo($f, 36)
    BE64 $f 40 ([uint64]$size); BE64 $f 48 ([uint64]$size)
    # CHS geometry per the VHD spec appendix
    [long]$total = $size / 512
    if ($total -gt 65535L * 16 * 255) { $total = 65535L * 16 * 255 }
    if ($total -ge 65535L * 16 * 63) { $spt = 255; $heads = 16; $cth = [long][math]::Floor($total / $spt) }
    else {
        $spt = 17; $cth = [long][math]::Floor($total / $spt); $heads = [int][math]::Floor(($cth + 1023) / 1024)
        if ($heads -lt 4) { $heads = 4 }
        if ($cth -ge $heads * 1024 -or $heads -gt 16) { $spt = 31; $heads = 16; $cth = [long][math]::Floor($total / $spt) }
        if ($cth -ge $heads * 1024) { $spt = 63; $heads = 16; $cth = [long][math]::Floor($total / $spt) }
    }
    $cyl = [int][math]::Floor($cth / $heads)
    $f[56] = ($cyl -shr 8) -band 255; $f[57] = $cyl -band 255; $f[58] = $heads; $f[59] = $spt
    BE32 $f 60 2
    [Guid]::NewGuid().ToByteArray().CopyTo($f, 68)
    [long]$sum = 0; foreach ($x in $f) { $sum += $x }
    BE32 $f 64 ([uint32](-bnot $sum -band 0xFFFFFFFFL))
    $out = New-Object byte[] ($size + 512)
    [Array]::Copy($data, $out, $size); [Array]::Copy($f, 0, $out, $size, 512)
    [IO.File]::WriteAllBytes($dest, $out)
    return $f
}
Section '(j) fixed VHD' {
    $vhd = $vhdPath; $bak = Join-Path $work 'vhd.osptbak'
    $footer = New-FixedVhd $clean $vhd
    $orig = Hash $vhd
    $r = Run-Cli @('restore-table', $vhd, '--backup', $bak, '--gpt', '--yes')
    Result '(j) GPT apply on a fixed VHD exits 0' ($r.Exit -eq 0) (Tail $r)
    $v = Run-Validate $vhd @('--expect-gpt', '--expect-count', '1', '--expect-entry', "1048576:$($volBytes):basic")
    Result '(j) validator accepts (backup header at the last DATA sector, footer excluded)' ($v.Exit -eq 0) (Tail $v)
    $fs = [IO.File]::OpenRead($vhd); $tail = New-Object byte[] 512; [void]$fs.Seek(-512, 'End'); [void]$fs.Read($tail, 0, 512); $len = $fs.Length; $fs.Dispose()
    Result '(j) VHD footer bytes unchanged and file length unchanged' ((($tail -join ',') -eq ($footer -join ',')) -and $len -eq ($cleanLen + 512))
    $tmpData = Join-Path $work 'vhd-data-only.bin'
    $fsIn = [IO.File]::OpenRead($vhd); $fsOut = [IO.File]::Create($tmpData); $buf = New-Object byte[] 1048576; $left = $cleanLen
    while ($left -gt 0) { $n = $fsIn.Read($buf, 0, [int][math]::Min($buf.Length, $left)); if ($n -le 0) { break }; $fsOut.Write($buf, 0, $n); $left -= $n }
    $fsIn.Dispose(); $fsOut.Dispose()
    $d = [RtUtil]::Diff($clean, $tmpData, [long[]](Gpt-Ranges $cleanLen))
    Result '(j) only the first 34 and last 33 DATA sectors changed' ($d[2] -eq 0 -and $d[1] -eq 0 -and $d[0] -gt 0) "inside=$($d[0]) outside=$($d[1])"
    Remove-Item $tmpData -Force -ErrorAction SilentlyContinue
    $vr = Verify24 $vhd
    Result '(j) recovery from the VHD gives 24/24 exact' $vr.Ok $vr.Line
    $r = Run-Cli @('undo-table', $vhd, '--backup', $bak, '--yes')
    Result '(j) undo exits 0' ($r.Exit -eq 0) (Tail $r)
    Result '(j) undo restores the original hash' ((Hash $vhd) -eq $orig)
}

# ---------------------------------------------------------------------------------------------------------------- (k) two partitions
Section '(k) cleaned-2part: two partitions' {
    $img = New-Copy $twoPart 'rt-two.img'; $bak = Join-Path $work 'two.osptbak'; $orig = Hash $img; $len = (Get-Item $img).Length
    $v1 = Fat32VolumeBytes $twoPart 1048576; $v2 = Fat32VolumeBytes $twoPart (66L * 1048576)
    $r = Run-Cli @('restore-table', $img, '--backup', $bak, '--gpt', '--select', '1,2', '--yes')
    Result '(k) GPT apply with both partitions exits 0' ($r.Exit -eq 0) (Tail $r)
    $v = Run-Validate $img @('--expect-gpt', '--expect-count', '2', '--expect-entry', "1048576:$($v1):basic", '--expect-entry', "$(66L * 1048576):$($v2):basic")
    Result '(k) validator accepts 2 entries at 1 MiB and 66 MiB' ($v.Exit -eq 0) (Tail $v)
    $d = [RtUtil]::Diff($twoPart, $img, [long[]](Gpt-Ranges $len))
    Result '(k) only LBA 0..33 and the last 33 sectors changed' ($d[2] -eq 0 -and $d[1] -eq 0 -and $d[0] -gt 0) "inside=$($d[0]) outside=$($d[1])"
    $vr = Verify24 $img
    Result '(k) recovery gives 24/24 exact (24 in total from the two copies of the data set)' $vr.Ok $vr.Line
    $r = Run-Cli @('undo-table', $img, '--backup', $bak, '--yes')
    Result '(k) undo exits 0' ($r.Exit -eq 0) (Tail $r)
    Result '(k) undo restores the original hash' ((Hash $img) -eq $orig)
}

# ---------------------------------------------------------------------------------------------------------------- (l) backup names
Section '(l) backup file name rules' {
    $img = New-Copy $clean 'rt-badname.img'; $orig = Hash $img
    $r = Run-Cli @('restore-table', $img, '--backup', (Join-Path $work 'x.txt'), '--gpt', '--yes')
    Result '(l) --backup x.txt is refused (exit 2)' (Refused $r) "exit=$($r.Exit) $(Tail $r)"
    Result '(l) ... nothing written, no x.txt created' (((Hash $img) -eq $orig) -and -not (Test-Path (Join-Path $work 'x.txt')))
    $bak = Join-Path $work 'named.osptbak'
    $r = Run-Cli @('restore-table', $img, '--backup', $bak, '--gpt', '--yes')
    Result '(l) .osptbak restore exits 0' ($r.Exit -eq 0) (Tail $r)
    Result '(l) description is written next to it as named.osptbak.txt and the backup is still a backup' ((Test-Path ($bak + '.txt')) -and (Test-Path $bak) -and ((Get-Item $bak).Length -gt 1000))
    $r = Run-Cli @('undo-table', $img, '--backup', $bak, '--yes')
    Result '(l) undo exits 0 and restores the original' (($r.Exit -eq 0) -and ((Hash $img) -eq $orig)) (Tail $r)
}
''
"SUMMARY: $($script:passes) passed, $($script:fails) failed"
if ($script:fails -eq 0) {
    Remove-Item $work, $vhdPath -Recurse -Force -ErrorAction SilentlyContinue
    Get-ChildItem (Join-Path $PSScriptRoot "out") -Filter "rt-*" -ErrorAction SilentlyContinue | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
}
exit $script:fails
