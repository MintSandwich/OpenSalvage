# Builds real Windows-formatted test disks (fixed VHD = raw image + 512-byte footer) for end-to-end recovery tests.
# MUST run elevated (mounting/formatting virtual disks needs admin). Only touches the .vhd files it creates in tests\images.
$ErrorActionPreference = 'Stop'
$tests = $PSScriptRoot
$data = Join-Path $tests 'data'
$out = Join-Path $tests 'images'
New-Item -ItemType Directory -Force $out | Out-Null
Start-Transcript -Path (Join-Path $out 'make-images.log') -Force | Out-Null

$deleteSet = @('todelete', 'bin\random_7_3MB.bin', 'photos\photo3.jpg', "docs\R$([char]0xE9)sum$([char]0xE9) $([char]0x2013) final versi$([char]0xF3)n (2).txt", 'music\sound2.wav', 'compressed\deleted-compressed.log')

function New-TestDisk([string]$name, [int]$sizeMB, [string]$fs, [string]$label, [scriptblock]$afterCopy) {
    $vhd = Join-Path $out "$name.vhd"
    if (Test-Path $vhd) { try { Dismount-DiskImage -ImagePath $vhd -ErrorAction SilentlyContinue | Out-Null } catch {}; Remove-Item $vhd -Force }
    $dp = Join-Path $env:TEMP "os_dp_$name.txt"
    "create vdisk file=`"$vhd`" maximum=$sizeMB type=fixed" | Set-Content $dp -Encoding ASCII
    diskpart /s $dp | Out-Null
    Remove-Item $dp
    $disk = Mount-DiskImage -ImagePath $vhd -PassThru | Get-Disk
    Initialize-Disk -Number $disk.Number -PartitionStyle MBR
    $part = New-Partition -DiskNumber $disk.Number -UseMaximumSize
    $part | Format-Volume -FileSystem $fs -NewFileSystemLabel $label -Confirm:$false -Force | Out-Null
    $mnt = Join-Path $out "mnt_$name"
    New-Item -ItemType Directory -Force $mnt | Out-Null
    $part | Add-PartitionAccessPath -AccessPath $mnt
    Copy-Item (Join-Path $data '*') $mnt -Recurse -Force
    if ($fs -eq 'NTFS') { compact /c /s:"$mnt\compressed" /i /q | Out-Null }
    & $afterCopy $mnt $disk $part
    Write-VolumeCache -FileSystemLabel $label -ErrorAction SilentlyContinue
    $part = Get-Partition -DiskNumber $disk.Number -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($part) { $part | Remove-PartitionAccessPath -AccessPath $mnt -ErrorAction SilentlyContinue }
    Dismount-DiskImage -ImagePath $vhd | Out-Null
    Remove-Item $mnt -Force -ErrorAction SilentlyContinue
    "$name done ($((Get-Item $vhd).Length) bytes)"
}

$deleteFiles = { param($mnt) foreach ($d in $deleteSet) { Remove-Item (Join-Path $mnt $d) -Recurse -Force } }

New-TestDisk 'ntfs-deleted' 300 'NTFS' 'TESTNTFS' $deleteFiles
New-TestDisk 'fat32-deleted' 200 'FAT32' 'TESTFAT32' $deleteFiles
New-TestDisk 'exfat-deleted' 200 'exFAT' 'TESTEXFAT' $deleteFiles
New-TestDisk 'ntfs-formatted' 300 'NTFS' 'TESTFMT' { param($mnt, $disk, $part)
    Write-VolumeCache -FileSystemLabel 'TESTFMT' -ErrorAction SilentlyContinue
    $part | Remove-PartitionAccessPath -AccessPath $mnt
    Get-Partition -DiskNumber $disk.Number | Select-Object -First 1 | Format-Volume -FileSystem NTFS -NewFileSystemLabel 'NEWEMPTY' -Confirm:$false -Force | Out-Null
    Get-Partition -DiskNumber $disk.Number | Select-Object -First 1 | Add-PartitionAccessPath -AccessPath $mnt
}
New-TestDisk 'ntfs-cleaned' 300 'NTFS' 'TESTCLEAN' { param($mnt, $disk, $part)
    Write-VolumeCache -FileSystemLabel 'TESTCLEAN' -ErrorAction SilentlyContinue
    $part | Remove-PartitionAccessPath -AccessPath $mnt
    Clear-Disk -Number $disk.Number -RemoveData -Confirm:$false
}
"ALL DONE"
Stop-Transcript | Out-Null
