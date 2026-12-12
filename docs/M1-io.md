# M1 — IO, devices, partitions, imaging
Files (yours only): `src/OpenSalvage.Core/IO/{IoNative.cs, DiskReader.cs, DeviceEnumerator.cs, DeviceGuard.cs}`,
`src/OpenSalvage.Core/Partitions/{PartitionReader.cs, FsDetector.cs, LostPartitionProbe.cs}`, `src/OpenSalvage.Core/Imaging/DiskImager.cs`.
P/Invoke: put all declarations in `internal static partial class IoNative` (namespace OpenSalvage.Core.IO), using
`[LibraryImport]` or `[DllImport]` (kernel32/advapi32), `SetLastError = true`, `SafeFileHandle`.

## DiskReader
- Devices (`\\.\…`): `CreateFileW(path, GENERIC_READ, FILE_SHARE_READ|FILE_SHARE_WRITE, null, OPEN_EXISTING, 0, null)`.
  NEVER request write access. Access denied → `UnauthorizedAccessException("Administrator rights are required to read <path>. Run OpenSalvage as administrator.")`.
  Length: IOCTL_DISK_GET_LENGTH_INFO (fallback DISK_GEOMETRY_EX.DiskSize). SectorSize: IOCTL_DISK_GET_DRIVE_GEOMETRY_EX
  BytesPerSector (fallback 512). For volume paths (`\\.\X:`) send FSCTL_ALLOW_EXTENDED_DASD_IO (ignore failure).
- Image files: `File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)`, SectorSize 512,
  reads via `RandomAccess.Read`. Fixed VHD: if the last 512 bytes begin with ASCII "conectix" → Length = fileLength − 512.
  File beginning with "conectix" (dynamic VHD) or "vhdxfile" → `NotSupportedException("Dynamic VHD/VHDX images are not supported. Convert them to a fixed VHD or raw image first.")`.
- `Read(offset, buffer)`: thread-safe positional reads (no shared file pointer: ReadFile with an OVERLAPPED offset on a
  synchronous handle, or RandomAccess). Devices: align start down / end up to SectorSize (clamped to Length), read
  through 4096-byte-aligned native bounce buffers (`NativeMemory.AlignedAlloc`, ≤ 4 MiB per ReadFile), copy out the
  requested slice. Returns bytes copied (0 if offset ≥ Length; short only at end). Negative offset → ArgumentOutOfRangeException.
- Media errors (Win32 23 CRC, 27 SECTOR_NOT_FOUND, 30 READ_FAULT, 31 GEN_FAILURE, 1117 IO_DEVICE, 121 SEM_TIMEOUT,
  483 DEVICE_HARDWARE_ERROR): retry the failed block as 64 KiB pieces, failed pieces sector by sector; sectors that still
  fail are zero-filled, counted (`BadSectorCount`, Interlocked) and merged into `BadRanges` (cap 10 000 ranges).
  If more than 2048 consecutive sectors fail, zero-fill the rest of that request without retrying (dying disk speed).
  Device gone (21 NOT_READY, 1167 DEVICE_NOT_CONNECTED, 433 NO_SUCH_DEVICE, 55 DEV_NOT_EXIST, 2, 3, 6) → throw `DeviceLostException`.
  ERROR_HANDLE_EOF (38) → treat as end. Other errors → IOException with the Win32 message.
- Small reads (≤ 64 KiB): serve through a thread-safe LRU cache of 64 KiB-aligned blocks (256 blocks). Larger reads bypass it.
- Dispose closes the handle and frees buffers; Read after Dispose → ObjectDisposedException.

## DeviceEnumerator (never throws; skip devices that fail)
- `IsElevated()`: WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(Administrator).
- `GetPhysicalDisks()`: try `\\.\PhysicalDrive0..63` opened with desired access 0 (works without admin for these IOCTLs):
  IOCTL_STORAGE_QUERY_PROPERTY (StorageDeviceProperty → vendor/product/serial strings at their offsets, BusType enum → "USB",
  "SATA", "NVMe", "SCSI", "SD", "MMC", "Virtual", "RAID", "SAS", "ATA", "1394", "Spaces"...; RemovableMedia),
  IOCTL_DISK_GET_DRIVE_GEOMETRY_EX (size, bytes/sector). VolumeLetters = letters whose volume extents are on this disk.
  IsSystemDisk = disk holding `Environment.GetFolderPath(Windows)`'s volume.
  DisplayName: `"Disk 1 — WD Elements 25A2 — 931.5 GB — USB — E:, F:"` (+ `" — SYSTEM DISK"`; `"(no media)"` if size 0).
- `GetVolumes()`: drive letters (DriveInfo, types Fixed/Removable only), path `\\.\E:`; DiskNumber via
  IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS (first extent); Size via IOCTL_DISK_GET_LENGTH_INFO on the volume; FileSystem/Label from
  DriveInfo (catch NotReady). DisplayName `"Volume E: \"Backup\" — NTFS — 931.5 GB (Disk 1)"`.
- `DescribeImageFile(path)`: Kind ImageFile, Size = image length (minus fixed-VHD footer), DisplayName `"Image: <file name> — <size>"`.

## DeviceGuard
- `GetDiskNumberForDevice`: `\\.\PhysicalDriveN` → N; `\\.\X:` → disk of that volume; anything else → -1.
- `GetDiskNumberForPath`: Path.GetFullPath → root (`X:\`); UNC/unknown → -1; open `\\.\X:` with access 0 →
  IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS → first extent disk number.
- `IsSameDisk(dest, source)`: image-file source → false. Volume source `\\.\X:` and dest root `X:\` → true.
  Otherwise true iff both disk numbers are ≥ 0 and equal. Never throws (return false on errors).

## FsDetector.ParseBootSector (needs ≥ 512 bytes; validate strictly, return null otherwise)
Require 0x55,0xAA at 510 for NTFS/FAT/exFAT.
- NTFS: "NTFS    " at 3. bps u16@0x0B ∈ {512,1024,2048,4096}; spc u8@0x0D (if > 0x80: spc = 1 << (256 − v)), power of two;
  TotalSectors i64@0x28 (>0); MftLcn i64@0x30; MftMirrLcn i64@0x38; clusters-per-record s8@0x40: ≥0 → v·clusterSize, <0 →
  2^(−v) bytes → MftRecordSize ∈ {1024,2048,4096}; SerialNumber u64@0x48. MftLcn·clusterSize must be < VolumeBytes.
- exFAT: "EXFAT   " at 3, bytes 11..63 all zero. VolumeLength u64@72 → TotalSectors; FatOffset u32@80; FatLength u32@84;
  ClusterHeapOffset u32@88; ClusterCount u32@92; RootDirCluster u32@96; Serial u32@100; BytesPerSectorShift u8@108 (9..12);
  SectorsPerClusterShift u8@109 (shift sum ≤ 25); NumberOfFats u8@110 (1 or 2) → NumFats.
- FAT12/16/32: jump byte 0xEB or 0xE9; bps u16@11 ∈ {512,1024,2048,4096}; spc u8@13 power of two ≤ 128; reserved u16@14 ≥ 1;
  numFATs u8@16 ∈ {1,2}; rootEntries u16@17; tot16 u16@19; media u8@21 (0xF0 or ≥ 0xF8); fatSz16 u16@22; tot32 u32@32;
  fatSz32 u32@36; rootCluster u32@44; label 11 bytes @71 (FAT32) or @43 (FAT12/16) (trim, ignore "NO NAME").
  FATSz = fatSz16 ≠ 0 ? fatSz16 : fatSz32; TotSec = tot16 ≠ 0 ? tot16 : tot32; RootDirSectors = (rootEntries·32 + bps−1)/bps;
  DataSec = TotSec − (reserved + numFATs·FATSz + RootDirSectors) (must be > 0); clusters = DataSec/spc →
  < 4085 FAT12, < 65525 FAT16, else FAT32 (FAT32 requires rootEntries = 0 and fatSz32 > 0). Never trust the "FAT32" text.
- Signature-only types (Type set, sizes 0): BitLocker "-FVE-FS-" at 3; ReFS "ReFS" at 3.
## FsDetector.Probe(disk, offset)
Reads max(512, SectorSize) bytes at offset → ParseBootSector. If null: ext2/3/4 (u16 0xEF53 at offset+1024+56),
HFS+ ("H+" or "HX" at offset+1024), APFS ("NXSB" at offset+32) → Type only. Returns null on read errors / offset beyond end.

## PartitionReader.Read
- LBA0 has 0x55AA and (an MBR entry of type 0xEE or "EFI PART" at LBA1) → GPT. Header: "EFI PART"; entries LBA u64@72,
  count u32@80 (≤ 1024), entry size u32@84 (≥ 128, multiple of 8). Entry: type GUID @0 (mixed-endian GUID → `new Guid(span)`),
  first LBA u64@32, last LBA u64@40, name UTF-16 @56 (72 bytes). Skip zero type GUIDs. Known names: EBD0A0A2-B9E5-4433-87C0-68B6B72699C7
  "Basic data", C12A7328-F81F-11D2-BA4B-00A0C93EC93B "EFI System", E3C9E316-0B5C-4DB8-817D-F92DF00215AE "Microsoft reserved",
  DE94BBA4-06D1-4D40-A16A-BFD50179D6AC "Windows recovery", 0FC63DAF-8483-4772-8E79-3D69D8477DE4 "Linux filesystem",
  7C3457EF-0000-11AA-AA11-00306543ECAC "Apple APFS", 48465300-0000-11AA-AA11-00306543ECAC "Apple HFS+",
  5808C8AA-7E8F-42E0-85D2-E1E90434CFB3 "LDM metadata", AF9B60A0-1431-4F62-BC68-3311714A69AD "LDM data",
  E75CAF8F-F680-4CEE-AFA3-B001E56EFC2D "Storage Spaces". If the primary header is invalid, use the backup header at the last LBA.
  If no GPT with the disk's sector size, retry assuming 4096-byte sectors (some USB bridges).
- Else MBR (0x55AA at 510): 4 entries at 446 (type @4, start LBA u32@8, sectors u32@12). Types 0x05/0x0F/0x85 = extended:
  walk EBRs (≤ 128, loop-safe): logical start = EBR LBA + entry1.start; next EBR = extended start + entry2.start.
  TypeName like "MBR 0x07 (NTFS/exFAT)" (0x01 FAT12, 0x04/0x06/0x0E FAT16, 0x0B/0x0C FAT32, 0x07 NTFS/exFAT, 0x27 Recovery, 0x83 Linux, 0x82 Linux swap).
  An MBR whose entries are all empty but LBA0 parses as a boot sector → whole device.
- No table but `ParseBootSector(LBA0)` succeeds → one partition {Scheme "Whole device", Offset 0, Length disk.Length}.
- For each partition: `FileSystem = FsDetector.Probe(disk, Offset)?.Type ?? FsType.Unknown`, Label from it. Clamp to disk
  length, drop entries starting beyond the end. Index 1..n in table order. Never throw for corrupt tables (return what you have).

## LostPartitionProbe.Probe (fast: at most a few hundred small reads)
Candidate offsets: LBA 63, 128, 2048, 4096 (×512) and every 1 MiB boundary below min(256 MiB, disk end); for every known and
newly found partition: its end and the next 1 MiB boundary after its end (repeat for chained finds). Also backup boot sectors:
the last sector of the disk and the last sector before each known partition's end — an NTFS boot sector found there implies a
partition starting at `pos − TotalSectors·bps`; an exFAT boot sector at +12 sectors and a FAT32 one at +6 sectors also imply
a start (verify the implied start: either a valid boot sector there, or accept the backup's parameters).
Accept NTFS/FAT/exFAT boot sectors whose VolumeBytes ≤ diskLength − offset + 1 MiB. Skip offsets equal to a known partition's
offset or lying strictly inside a known partition that has a supported FS. Return new PartitionInfo {Scheme "Found",
IsLost true, Offset, Length = VolumeBytes (+ bps for NTFS), FileSystem, Label}, sorted by offset, Index 0 (caller re-numbers).
Calls ctl?.Checkpoint() between reads.

## DiskImager.CreateImage
Throw InvalidOperationException("The image file must not be on the disk you are recovering from.") when
`DeviceGuard.IsSameDisk(destinationPath, source.Path)`. Check free space (DriveInfo of destination) ≥ remaining bytes, else
IOException with a clear message. resume=true and file exists → continue at existing length rounded down to 1 MiB (truncate there);
else create/overwrite. 4 MiB chunks, read-ahead (read chunk N+1 while writing chunk N), FileStream with large buffer,
`status.SetPhase("Creating disk image", length)`, Done += bytes, `status.BadSectors` = source.BadSectorCount delta,
ctl.Checkpoint() per chunk. Bad ranges inside the imaged span appended to `destinationPath + ".badsectors.txt"` (hex offsets
+ lengths). Flush at the end; on cancel flush what was written (so it can be resumed) and rethrow.
