# M2 — NTFS (namespace OpenSalvage.Core.FileSystems.Ntfs)
Files (yours only): `src/OpenSalvage.Core/FileSystems/Ntfs/{NtfsVolume.cs, MftRecordParser.cs, Lznt1.cs}` (+ `NtfsInternals.cs` if useful).
You may call M1's `FsDetector.ParseBootSector` / `FsDetector.Probe` (see SPEC.md) to parse the boot sector.

## On-disk facts (little-endian)
- Record header: "FILE" @0; USA offset u16@4; USA count u16@6; LSN u64@8; sequence u16@0x10; link count u16@0x12;
  first attribute offset u16@0x14; flags u16@0x16 (0x01 in use, 0x02 directory); used size u32@0x18; allocated size u32@0x1C;
  base record ref u64@0x20 (0 = base record); next attr id u16@0x28; record number u32@0x2C (NTFS 3.1+, valid when USA offset ≥ 0x30).
- Fixups: stride = recordSize / (usaCount − 1) (512 in practice). For i in 1..usaCount−1 the last 2 bytes of stride block i−1
  must equal USA[0] (the update sequence number) and are replaced by USA[i]. Mismatch → record is torn/damaged → reject it.
  Always apply fixups on a copy (never on the caller's/disk buffer).
- Attribute header: type u32@0 (0xFFFFFFFF = end), length u32@4, nonResident u8@8, nameLength u8@9 (UTF-16 chars),
  nameOffset u16@0x0A, flags u16@0x0C (0x0001 compressed, 0x4000 encrypted, 0x8000 sparse).
  Resident: valueLength u32@0x10, valueOffset u16@0x14. Non-resident: startVcn u64@0x10, lastVcn u64@0x18, runlist offset u16@0x20,
  compression unit exponent u16@0x22, allocated size u64@0x28, data size u64@0x30, initialized size u64@0x38 (only valid in the
  first piece, startVcn = 0). Validate length ≥ 0x18, 8-aligned, inside used size; stop on any violation.
- Types: 0x10 $STANDARD_INFORMATION (created FILETIME @0, modified @8), 0x20 $ATTRIBUTE_LIST, 0x30 $FILE_NAME, 0x60 $VOLUME_NAME
  (UTF-16 label), 0x80 $DATA (the unnamed one is the file content; ignore named streams = ADS), 0x90/0xA0 index (ignore).
- $FILE_NAME value: parent ref u64@0 (low 48 bits record number, high 16 bits sequence), created @8, modified @0x10,
  real size u64@0x30 (often stale), flags u32@0x38 (0x10000000 = directory), name length u8@0x40, namespace u8@0x41
  (0 POSIX, 1 Win32, 2 DOS, 3 Win32&DOS), name UTF-16 @0x42. Prefer Win32 or Win32&DOS, then POSIX, DOS (8.3) only as last resort.
- Runlist: header byte h: lenSize = h & 0xF, offSize = h >> 4, h == 0 ends. Length = unsigned lenSize bytes; offset = SIGNED
  offSize bytes relative to the previous LCN; offSize == 0 → sparse run (Lcn = −1, previous LCN unchanged).
  Reject runs with lenSize 0 or > 8, offSize > 8, length ≤ 0, or a resulting LCN < 0 or ≥ total clusters (mark item Poor and
  keep only the valid prefix).
- $ATTRIBUTE_LIST entries: type u32@0, entry length u16@4, name length u8@6, name offset u8@7, start VCN u64@8,
  file ref u64@0x10 (record holding that attribute piece), attribute id u16@0x18. The list may itself be non-resident (read it via its runs; cap 16 MiB).
- Boot: cluster size = bps·spc; MFT at MftLcn·clusterSize + partitionOffset; if record 0 there fails validation try MftMirrLcn.
  Record 0 = $MFT: its unnamed $DATA runlist (possibly split over extension records via $ATTRIBUTE_LIST — handle it) gives the
  full MFT location; record count = data size / record size. Record 3 = $Volume ($VOLUME_NAME = Label), 5 = root dir,
  6 = $Bitmap (unnamed $DATA = cluster allocation bitmap, bit i of byte i/8 set = cluster in use), 11 = $Extend.

## MftRecordParser
- `GetRecordSize(header)`: "FILE" signature, allocated size u32@0x1C ∈ {1024, 2048, 4096}, USA offset ∈ [0x28, 0x200) and even,
  USA count == size/512 + 1, first attribute offset in [0x30, size) and 8-aligned, used size ≤ allocated size → return size, else 0.
- `Parse(record)`: validates as above, applies fixups to a copy, walks attributes and fills an `MftRecordInfo`
  (Models.cs): InUse/IsDirectory flags, Sequence, RecordNumber, BaseRecordRef, best Name + ParentRef, times from
  $STANDARD_INFORMATION (fallback $FILE_NAME) via `TimeUtil.FromFileTime`, unnamed $DATA: resident → ResidentData (copy,
  ≤ record size) + DataSize; non-resident → Runs (+DataStartVcn), DataSize/ValidLength/AllocatedSize (from the startVcn = 0
  piece), Compressed/Encrypted/Sparse flags, CompressionUnitExponent; HasAttributeList. Directory-ness also from $FILE_NAME flags.
  Returns null when invalid. Must never throw (catch everything → null). This is also used by M5 on raw sectors found
  during the deep scan, so it has to be fast and allocation-light.

## NtfsVolume
- `TryOpen(disk, partitionOffset, boot)`: boot null → `FsDetector.Probe`. Must be NTFS. Validate record 0 ("FILE", name "$MFT"
  if present). Build MftExtents (absolute device ranges of the $MFT runs). Return null (never throw) if anything is wrong.
  Length = TotalSectors·bps (+ one sector). Label from record 3.
- `Enumerate(sink, rootId, volumeIndex, ctl, status)`:
  1. `status.SetPhase("Reading MFT (partition at …)", recordCount, "records")`. Read the MFT through its extents in ≥ 1 MiB
     chunks, parse every record (Parse), keep compact per-record info in arrays indexed by record number (do not keep raw
     buffers). Checkpoint per chunk; Done = records processed. Records that fail to parse are skipped.
  2. Merge extension records (BaseRecordRef ≠ 0) into their base record: $DATA pieces sorted by DataStartVcn
     (concatenate runs; the startVcn 0 piece provides sizes) and a $FILE_NAME if the base has none. Use $ATTRIBUTE_LIST of base
     records when present (resident or non-resident) to find extension records (validate their BaseRecordRef points back).
  3. Load $Bitmap (record 6) if size ≤ 512 MiB; used for quality of deleted files.
  4. Build the tree. Skip records 0..23 except 5 (root) and anything whose parent is 11 ($Extend) or another metafile.
     Record 5 maps to `rootId` (do not emit it). Each other record gets `sink.NewId()`. Parent resolution for a record with
     ParentRef (pnum, pseq): valid iff pnum < count, parent record parsed and is a directory, and
     (pseq == 0 || parent.Sequence == pseq || (!parent.InUse && parent.Sequence == (ushort)(pseq + 1))) — NTFS bumps the
     sequence number when it frees a record, so children of a DELETED folder carry the old sequence. Invalid parent → put under a
     folder "Lost & found (orphans)" (create lazily under rootId, Source Ntfs, IsDeleted true). Break parent cycles (walk with a
     visited set / depth cap; on cycle re-parent to the orphan folder). Records without any name are skipped.
  5. Emit `RecoveredItem`s: Name, IsDirectory, IsDeleted = !InUse (also true for items under deleted ancestors is NOT required),
     Size = DataSize (directories 0), ValidLength = initialized size when < DataSize else −1, times, Source Ntfs, VolumeIndex,
     Runs = runs mapped to device offsets (`partitionOffset + lcn·clusterSize`, length clusters·clusterSize; sparse → DataRun(0, len, true)),
     ResidentData for resident data (truncate to DataSize), Compression = Lznt1 + CompressionUnitBytes = clusterSize << exponent when
     the compressed flag is set, Note "NTFS-compressed" / "EFS-encrypted: recovered content will be unreadable" / "sparse".
     Hard links: emit a file once (first Win32 name).
  6. Quality: existing files Good. Deleted resident → Good. Deleted non-resident → check its non-sparse clusters in $Bitmap:
     none in use → Good; first cluster in use → Overwritten; some in use → Partial; no bitmap → Unknown. Encrypted → Poor.
     Runs failing validation → Poor. A file with DataSize > 0 but no runs and no resident data → NoData.
- `EmitOrphans(...)`: records = orphan MFT records found by the deep scan inside this partition (partitionOffset ≥ 0) or with
  unknown partition (partitionOffset < 0). Dedupe by (RecordNumber, Sequence) keeping the first; merge extension records into
  their base (by base record number). Build the tree among them by ParentRef with the same sequence rule; unresolved parents →
  directly under rootId. Emit like Enumerate with Source NtfsOrphan, IsDeleted true, Quality Unknown (no bitmap), runs mapped
  with partitionOffset/clusterSize and validated against partitionLength (out of range → Runs empty, Quality NoData). When
  partitionOffset < 0: Runs empty, Quality NoData, Note "Partition not found — data location unknown" (resident data still Good).
  Skip system records (< 24) and nameless records. Checkpoint every 4096 records.

## Lznt1.Decompress(input, output)
Chunks: u16 header h; h == 0 → stop. chunkDataLen = (h & 0x0FFF) + 1 (bytes after the header). If (h & 0x8000) == 0 the chunk
is stored: copy chunkDataLen bytes (normally 4096). Otherwise decode into a 4096-byte output window: read a flag byte; for each
of its 8 bits (LSB first) while input remains in the chunk: bit 0 → copy one literal byte; bit 1 → read u16 token t; with
pos = bytes produced so far in this chunk (pos ≥ 1), compute: lengthMask = 0xFFF, offsetShift = 12; for (i = pos − 1; i ≥ 0x10; i >>= 1)
{ lengthMask >>= 1; offsetShift--; } length = (t & lengthMask) + 3; back = (t >> offsetShift) + 1; copy length bytes from
out[pos − back] byte by byte (overlap allowed). Invalid back reference → stop and return bytes produced. Never write past output.
