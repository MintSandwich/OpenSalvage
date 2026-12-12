# M5 — Scan engine and sessions (namespace OpenSalvage.Core.Scanning)
Files (yours only): `src/OpenSalvage.Core/Scanning/{ScanEngine.cs, FileSystemFactory.cs, SessionStore.cs}`
(+ `ScanHelpers.cs` if useful). NOT ScanSession.cs (shared, read-only for you).

## FileSystemFactory.TryOpen(disk, offset, boot)
boot ??= FsDetector.Probe(disk, offset). Ntfs → NtfsVolume.TryOpen; Fat12/16/32 → FatVolume.TryOpen; ExFat → ExFatVolume.TryOpen
(passing boot); otherwise null. Catch everything except OperationCanceledException/DeviceLostException → null.

## ScanEngine.QuickScan(options, ctl, status)
1. `status.SetPhase("Reading partition table", 0)`. parts = PartitionReader.Read(disk); if options.SearchLostPartitions →
   add LostPartitionProbe.Probe(disk, parts, ctl). Merge into session.Partitions (lock it): keep existing entries (e.g. found by an
   earlier deep scan), add new ones whose Offset is not present; sort by Offset; renumber Index 1..n.
2. For each partition (by offset) not in session.ScannedVolumeOffsets: vol = FileSystemFactory.TryOpen(disk, p.Offset). null →
   status.AddLog("Partition N: <fs> — file listing not supported here; Deep Scan can still find files by content."), continue.
   Else update p.FileSystem/p.Label, create the root item {Id = NewId, ParentId −1, IsDirectory, Source Virtual, VolumeIndex =
   index in session.Partitions, Name = "Partition N: NTFS \"Label\" — 465.8 GB" (+ " (lost partition)" when IsLost)}, session.Add(root),
   vol.Enumerate(session, root.Id, idx, ctl, status), add p.Offset to ScannedVolumeOffsets. Exceptions other than cancel/device-lost:
   log them ("Partition N: error … — continuing") and continue with the next partition.
3. session.QuickScanDone = true. status.Phase = "Quick scan complete".

## ScanEngine.DeepScan(options, ctl, status)
0. If !session.QuickScanDone → QuickScan first (same ctl/status).
1. Range: start = align-down(options.RangeStart, step), end = options.RangeEnd < 0 ? disk.Length : min(RangeEnd, disk.Length),
   step = max(options.ScanStepBytes, disk.SectorSize) (must be a power of two). If session.DeepScanNextOffset ∈ [start, end) and
   session.DeepScanRangeStart == start && session.DeepScanRangeEnd == end → resume from DeepScanNextOffset. Store the range in the session.
2. Prepare: open NtfsVolume for every NTFS partition in session.Partitions to collect MftExtents (skip set: sorted list of
   ranges); knownStarts = HashSet of FirstDataOffset (≥ 0) of all items in session.Snapshot(); carver = new Carver(disk, options.CarveExtensions).
3. Sequential pass with read-ahead (a producer Task reads 4 MiB chunks into a pool of 3 buffers via a bounded queue while the
   consumer processes; on exit/cancel stop and drain the producer cleanly — no leaked tasks or buffers).
   `status.SetPhase("Deep scan", end − start)`; per chunk: Done = pos − start, CurrentOffset, ScannedBytes, ZeroBytes,
   BadSectors = disk.BadSectorCount; session.DeepScanNextOffset = start of the next unprocessed chunk; ctl.Checkpoint().
   For each position p (step-aligned) in the chunk — `head` = span from p to the chunk end; when fewer than 4096 bytes remain in the
   chunk and p + 4096 ≤ device end, read 4096 bytes at p with disk.Read into a scratch buffer and use that instead:
   a. All-zero step block (`head[..step].IndexOfAnyExcept((byte)0) < 0`) → ZeroBytes += step; continue.
   b. Boot sector (options.SearchLostPartitions, head[510] == 0x55 && head[511] == 0xAA, FsDetector.ParseBootSector(head) is NTFS/FAT/exFAT):
      candidate starts = p (primary), and for backups: NTFS p − TotalSectors·bps, exFAT p − 12·bps, FAT32 p − 6·bps. For each
      candidate start s ≥ 0 not in ScannedVolumeOffsets (and not equal to an existing partition offset that already failed this
      scan — remember tried offsets): vol = FileSystemFactory.TryOpen(disk, s, bootInfo) (for s == p pass null so the primary is
      re-read; for backups pass the parsed backup info). Success → add PartitionInfo {Scheme "Found", IsLost true, Offset s, Length
      vol.Length, FileSystem, Label} (lock, renumber), create its root item and Enumerate immediately (as in QuickScan), add to
      ScannedVolumeOffsets, extend the MFT skip set (NTFS) and knownStarts (wrap the sink to record FirstDataOffset of items added).
      Log "Found lost partition …". Then continue the pass.
   c. NTFS record (options.FindMftRecords, head starts with "FILE", p not inside an MFT skip range): n = MftRecordParser.GetRecordSize(head);
      n > 0 and head.Length ≥ n → rec = MftRecordParser.Parse(head[..n]); rec != null && rec.Name != null → add
      PendingMftRecord {DeviceOffset p, Record rec} to session.PendingMftRecords (lock). Continue (no carving at a FILE record).
   d. Carving (options.Carve): skip if p < carveSkipUntil, or options.SkipKnownFiles && knownStarts.Contains(p). hit = carver.TryCarve(p, head).
      If an earlier carved item with SizeIsExact == false extends beyond p → trim it: Size = p − itsStart, Runs = [DataRun(itsStart, newSize)],
      session.AdjustFileBytes(delta). Emit item {Name = $"file_{p / 512:D10}.{ext}", Size = hit.Size, Runs = [DataRun(p, hit.Size)],
      IsDeleted true, Source Carved, Category hit.Category, Quality Unknown, times from hit.TimestampUtc, Note = hit.Description,
      ParentId = folder "Carved files (raw scan)" → sub-folder per category (FileTypes.CategoryName) — create these Virtual
      folders lazily (category folder IsDirectory, Source Virtual)}. If hit.SizeIsExact → carveSkipUntil = align-up(p + Size, step);
      else remember it as the open item.
4. Finish (also in a finally-path when cancelled, before rethrowing): ProcessOrphans; session.DeepScannedBytes/ZeroBytes updated.
   Completed → session.DeepScanNextOffset = −1, DeepScanDone = true, log "Deep scan complete: X% of scanned area is empty (all
   zeros) — on SSDs this usually means TRIM erased it" (only when ZeroBytes > 50%).
5. ProcessOrphans: take session.PendingMftRecords (lock, then clear it). Group by the NTFS partition containing the record
   (session.Partitions with FileSystem Ntfs and Offset ≤ DeviceOffset < Offset + Length). For each group: cluster size from
   NtfsVolume.TryOpen (or FsDetector.Probe), default 4096 with a log note; root "Lost files – old MFT records (partition N)"
   (Virtual, top level) → NtfsVolume.EmitOrphans(disk, recs, p.Offset, p.Length, clusterSize, session, rootId, idx, ctl, status).
   Records outside any NTFS partition → root "Lost files – MFT records (partition unknown)" → EmitOrphans with partitionOffset −1.
6. Status logs for every notable event (partition found, counts, errors). Never let one bad structure abort the pass.

## SessionStore (format: GZip(Fastest) stream of a BinaryWriter)
Magic "OSSESS", u16 version 1. Write: SourcePath, SourceDescription, SourceLength, SectorSize, flags (QuickScanDone, DeepScanDone),
DeepScanNextOffset, DeepScanRangeStart, DeepScanRangeEnd, DeepScannedBytes, ZeroBytes, LastId, Partitions (all fields),
ScannedVolumeOffsets, PendingMftRecords (DeviceOffset + every MftRecordInfo field; Runs as count + pairs), Items (every
RecoveredItem field incl. Checked; Runs as count + (offset, length, sparse); ResidentData as length (−1 = null) + bytes; nullable
strings with a presence flag). Write to `path + ".tmp"` then File.Move(overwrite: true) so a crash never corrupts an existing
session. Load validates magic/version (InvalidDataException with a friendly message), restores everything (items through
session.Add in order), session.EnsureNextIdAtLeast(LastId). status (optional): Phase "Saving session"/"Loading session",
Done/Total in items.
