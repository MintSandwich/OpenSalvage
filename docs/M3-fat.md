# M3 — FAT12/16/32 and exFAT (namespace OpenSalvage.Core.FileSystems.Fat)
Files (yours only): `src/OpenSalvage.Core/FileSystems/Fat/{FatVolume.cs, ExFatVolume.cs}` (+ `FatShared.cs` if useful).
Boot sector parsing: call M1 `FsDetector.Probe(disk, offset)` when `boot` is null (see SPEC.md / M1 for BootSectorInfo fields).
`TryOpen` returns null (never throws) when the type does not match or the geometry is inconsistent with the device size.

## Common
- FAT table access: do not load huge FATs at once. Read FAT #1 lazily in 64 KiB pages with a small page cache (≤ 64 MiB total).
  If reading FAT #1 fails or a page is all garbage, FAT #2 (if present) may be used.
- Cluster N (N ≥ 2) offset = partitionOffset + dataStart + (N − 2)·clusterSize. Valid clusters: 2 ≤ N < clusterCount + 2.
- Emit `RecoveredItem` for every directory and file (existing and deleted), recursively; Source Fat or ExFat; VolumeIndex;
  top-level entries get ParentId = rootId. Directories: IsDirectory, Size 0, no runs.
- Runs: coalesce consecutive clusters into one DataRun; total ≥ Size (reading stops at Size). Cap chains at clusterCount steps
  (loop-safe) and stop at free/bad/out-of-range entries (mark Poor if the chain ends before Size is covered).
- Deleted file data: FAT chains of deleted files are zeroed, so assume CONTIGUOUS clusters from the first cluster for
  ceil(Size/clusterSize) clusters (clamped to the volume; mark Poor if clamped). Quality for deleted files: all those clusters
  free in the current FAT/bitmap → Good; first cluster in use → Overwritten; some in use → Partial. First cluster 0 with Size > 0
  → NoData. Existing files → Good.
- Directory recursion: track visited directory start clusters; depth cap 64; cap entries per directory at 1 000 000.
  Deleted directories: read their clusters contiguously (unknown size: continue while the next cluster is free in the FAT and
  still looks like directory entries, max 256 clusters); recurse only if the first cluster's first entry is "." (FAT) or the
  data parses as plausible directory entries (exFAT) — otherwise the folder is still listed but its contents are gone.
- Progress: `status.SetPhase("Reading FAT directories (partition at …)", 0, "files")` (indeterminate), Done = entries processed.
  ctl.Checkpoint() at least every 256 entries.

## FAT12/16/32 (FatVolume)
- Layout: fatStart = reserved·bps; rootDir (FAT12/16) at (reserved + numFATs·FATSz)·bps with rootEntries·32 bytes;
  dataStart = (reserved + numFATs·FATSz + RootDirSectors)·bps. FAT32 root = cluster chain from RootCluster.
  FAT entries: FAT12 = 12-bit packed (entry N at byte N + N/2; odd N → >> 4, even → & 0xFFF); FAT16 u16; FAT32 u32 & 0x0FFFFFFF.
  End-of-chain ≥ 0xFF8 / 0xFFF8 / 0x0FFFFFF8; bad = 0xFF7 / 0xFFF7 / 0x0FFFFFF7; free = 0.
- 32-byte entries: name 11 bytes @0, attr @11 (0x0F = LFN, 0x08 volume label, 0x10 directory), create time u16@14, create date u16@16,
  first cluster high u16@20 (FAT32 only; ignore on FAT12/16), write time u16@22, write date u16@24, first cluster low u16@26, size u32@28.
  First byte 0x00 = end of directory (stop), 0xE5 = deleted, 0x05 = real 0xE5 character. Skip "." and "..". Volume label entries
  give Label (root only). Timestamps via `TimeUtil.FromDos(date, time)` (local time).
- Long file names: LFN entries precede the 8.3 entry in reverse order: seq u8@0 (0x40 = last), name chars UTF-16 at
  1..10 (5), 14..25 (6), 28..31 (2); checksum u8@13; 0x0000 terminates, 0xFFFF pads. Live entries: validate sequence and
  checksum (sum = ((sum & 1) << 7) + (sum >> 1) + c over the 11 short-name bytes). Deleted entries: every LFN entry's first byte
  became 0xE5 too, so collect the consecutive deleted LFN entries immediately before the deleted 8.3 entry (physical order is
  last-part-first), concatenate in reverse physical order, and accept the long name when the checksum matches with the short
  name's first byte replaced by the upper-cased first character of the long name (or by any byte if no candidate matches but the
  long name is valid UTF-16 without control characters). Otherwise use the 8.3 name with its lost first char shown as '_'.
- Deleted 8.3-only names: "_ESUME.DOC" style (first char unknown → '_').

## exFAT (ExFatVolume)
- Geometry from BootSectorInfo: fat at FatOffsetSectors·bps, heap at ClusterHeapOffsetSectors·bps, ClusterCount, RootDirCluster.
  FAT entries u32 (free 0, bad 0xFFFFFFF7, end ≥ 0xFFFFFFF8). Root directory = FAT chain from RootDirCluster.
- Allocation bitmap: root entry type 0x81 (first cluster u32@20, data length u64@24) → bit (N−2) set = cluster N in use. Up-case
  table 0x82 (ignore). Volume label 0x83 (char count u8@1, UTF-16 @2, max 11 chars).
- Entry sets: File entry 0x85 (deleted: 0x05): secondary count u8@1 (2..18), attributes u16@4 (0x10 directory), create timestamp u32@8,
  modified timestamp u32@12, create 10ms u8@20, modified 10ms u8@21, create UTC offset u8@22, modified UTC offset u8@23
  (bit 7 = valid, low 7 bits signed 15-minute units). Timestamp u32: low 16 bits = DOS time, high 16 bits = DOS date →
  `TimeUtil.FromDos(date, time, tenMs, offsetMinutes or null)`.
  Stream extension 0xC0 (deleted 0x40): flags u8@1 (bit0 allocation possible, bit1 NoFatChain), name length u8@3, valid data
  length u64@8, first cluster u32@20, data length u64@24. File name entries 0xC1 (deleted 0x41): 15 UTF-16 chars @2.
  Type 0x00 = end of directory. Deleted entry sets: same structure with bit 7 cleared — parse them the same way, IsDeleted = true.
  Validate set checksum only for live sets (u16@2 of the File entry; skip bytes 2..3 of the first entry) — on mismatch still accept
  if the structure is plausible.
- Data: NoFatChain → contiguous clusters; else follow the FAT chain (existing files). Deleted with FAT chain flag: try following the
  chain if every link is valid and the chain length matches ceil(DataLength/clusterSize), else assume contiguous.
  ValidLength = valid data length when < DataLength.
