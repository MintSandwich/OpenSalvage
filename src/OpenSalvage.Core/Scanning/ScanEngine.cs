// M5 — scan engine: quick scan (partition table + file-system enumeration) and deep scan
// (lost partitions, orphan MFT records, signature carving). The source device is only ever read.
using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using OpenSalvage.Core.Carving;
using OpenSalvage.Core.FileSystems.Ntfs;
using OpenSalvage.Core.Partitions;

namespace OpenSalvage.Core.Scanning;

public sealed class ScanEngine
{
    private const int ChunkBytes = 4 << 20;
    private const int Lookahead = 4096;
    private const int BufferCount = 3;
    private const string CarvedRootName = "Carved files (raw scan)";

    private readonly IDiskReader _disk;
    private readonly ScanSession _session;

    public ScanEngine(IDiskReader disk, ScanSession session)
    {
        _disk = disk ?? throw new ArgumentNullException(nameof(disk));
        _session = session ?? throw new ArgumentNullException(nameof(session));
    }

    // =====================================================================================================
    // Quick scan
    // =====================================================================================================
    public void QuickScan(ScanOptions options, OperationControl ctl, OperationStatus status)
    {
        ArgumentNullException.ThrowIfNull(options);
        status.SetPhase("Reading partition table", 0);
        var found = new List<PartitionInfo>();
        try { found.AddRange(PartitionReader.Read(_disk)); }
        catch (Exception ex) when (ScanHelpers.IsRecoverable(ex))
        {
            Interlocked.Increment(ref status.Errors);
            status.AddLog($"Could not read the partition table ({ex.Message}) — continuing");
        }
        ctl.Checkpoint();
        if (options.SearchLostPartitions)
        {
            status.Detail = "Looking for lost partitions";
            try { found.AddRange(LostPartitionProbe.Probe(_disk, found.ToList(), ctl)); }
            catch (Exception ex) when (ScanHelpers.IsRecoverable(ex))
            {
                Interlocked.Increment(ref status.Errors);
                status.AddLog($"Lost-partition search failed ({ex.Message}) — continuing");
            }
            status.Detail = "";
        }
        MergePartitions(found);

        int i = 0;
        while (true)
        {
            PartitionInfo p;
            int idx;
            lock (_session.Partitions)
            {
                if (i >= _session.Partitions.Count) break;
                idx = i;
                p = _session.Partitions[i];
                i++;
            }
            ctl.Checkpoint();
            if (IsScanned(p.Offset)) continue;
            try
            {
                var vol = FileSystemFactory.TryOpen(_disk, p.Offset);
                if (vol == null)
                {
                    status.AddLog($"Partition {p.Index}: {FsNames.Of(p.FileSystem)} — file listing not supported here; Deep Scan can still find files by content.");
                    continue;
                }
                status.SetPhase($"Scanning partition {p.Index} ({FsNames.Of(vol.Type)})", 0, "records");
                EnumeratePartition(idx, p, vol, _session, ctl, status);
            }
            catch (Exception ex) when (ScanHelpers.IsRecoverable(ex))
            {
                Interlocked.Increment(ref status.Errors);
                status.AddLog($"Partition {p.Index}: error {ex.Message} — continuing");
            }
        }
        _session.QuickScanDone = true;
        status.Phase = "Quick scan complete";
    }

    /// <summary>Adds new partitions (by offset) keeping existing ones and their indexes stable, then renumbers 1..n.</summary>
    private void MergePartitions(List<PartitionInfo> found)
    {
        lock (_session.Partitions)
        {
            var list = _session.Partitions;
            bool hadAny = list.Count > 0;
            var fresh = new List<PartitionInfo>();
            foreach (var f in found)
            {
                if (f == null) continue;
                bool exists = false;
                foreach (var e in list) if (e.Offset == f.Offset) { exists = true; break; }
                if (!exists) foreach (var e in fresh) if (e.Offset == f.Offset) { exists = true; break; }
                if (!exists) fresh.Add(f);
            }
            fresh.Sort((a, b) => a.Offset.CompareTo(b.Offset));
            // Items of earlier scans reference partitions by list index, so only sort when the list was empty.
            list.AddRange(fresh);
            if (!hadAny) list.Sort((a, b) => a.Offset.CompareTo(b.Offset));
            for (int k = 0; k < list.Count; k++) list[k].Index = k + 1;
        }
    }

    private bool IsScanned(long offset)
    {
        lock (_session.ScannedVolumeOffsets) return _session.ScannedVolumeOffsets.Contains(offset);
    }

    private static string RootName(PartitionInfo p)
    {
        string label = string.IsNullOrEmpty(p.Label) ? "" : $" \"{p.Label}\"";
        return $"Partition {p.Index}: {FsNames.Of(p.FileSystem)}{label} — {Fmt.Size(p.Length)}{(p.IsLost ? " (lost partition)" : "")}";
    }

    /// <summary>Creates the partition root item and lists the whole volume into it.</summary>
    private void EnumeratePartition(int idx, PartitionInfo p, IFileSystemVolume vol, IScanSink sink, OperationControl ctl, OperationStatus status)
    {
        p.FileSystem = vol.Type;
        if (!string.IsNullOrEmpty(vol.Label)) p.Label = vol.Label;
        if (p.Length <= 0) p.Length = vol.Length;
        var root = new RecoveredItem
        {
            Id = sink.NewId(), ParentId = -1, Name = RootName(p), IsDirectory = true,
            Source = FileSource.Virtual, VolumeIndex = idx,
        };
        _session.Add(root);
        try
        {
            vol.Enumerate(sink, root.Id, idx, ctl, status);
        }
        catch (Exception ex) when (ScanHelpers.IsRecoverable(ex))
        {
            Interlocked.Increment(ref status.Errors);
            status.AddLog($"Partition {p.Index}: error while listing files: {ex.Message} — keeping what was found");
        }
        finally
        {
            // also after a cancel: the root and the partial listing exist now, a resumed scan must not list the volume twice
            lock (_session.ScannedVolumeOffsets) _session.ScannedVolumeOffsets.Add(p.Offset);
        }
    }

    // =====================================================================================================
    // Deep scan
    // =====================================================================================================
    private sealed class ScanChunk
    {
        public byte[] Buf = Array.Empty<byte>();
        public long Pos;
        public int Len;      // bytes belonging to this chunk
        public int Valid;    // bytes valid in Buf (Len + look-ahead, bounded by the device end)
        public Exception? Error;
        public bool Last;    // final chunk of the pass
    }

    private sealed class ScanDeepState
    {
        public ScanOptions Options = null!;
        public long Step, Start, End;
        public ScanRangeSet MftSkip = new();
        public HashSet<long> KnownStarts = new();
        public HashSet<long> TriedBoot = new();
        public Carver? Carver;
        public IScanSink Sink = null!;
        public long CarveSkipUntil;
        public RecoveredItem? OpenItem;
        public long OpenStart;
        public long CarvedRootId = -1;
        public readonly Dictionary<string, long> CarvedFolders = new();
        public long BaseScanned, BaseZero, ScannedLocal, ZeroLocal;
        public int CarvedFound, MftFound, PartitionsFound;
        public long Tick;
    }

    public void DeepScan(ScanOptions options, OperationControl ctl, OperationStatus status)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!_session.QuickScanDone) QuickScan(options, ctl, status);

        long devLen = _disk.Length;
        long step = Math.Max(options.ScanStepBytes, _disk.SectorSize);
        step = Math.Clamp(ScanHelpers.RoundUpPow2(Math.Max(1, step)), 1, 1 << 20);
        long start = Math.Clamp(options.RangeStart, 0, devLen);
        start = ScanHelpers.AlignDown(start, step);
        long end = options.RangeEnd < 0 ? devLen : Math.Min(options.RangeEnd, devLen);

        long pos = start;
        bool resumed = false;
        long next = _session.DeepScanNextOffset;
        if (next >= start && next < end && _session.DeepScanRangeStart == start && _session.DeepScanRangeEnd == end)
        {
            pos = Math.Max(start, ScanHelpers.AlignDown(next, step));
            resumed = true;
        }
        _session.DeepScanRangeStart = start;
        _session.DeepScanRangeEnd = end;
        _session.DeepScanDone = false;
        if (!resumed) { _session.DeepScannedBytes = 0; _session.ZeroBytes = 0; }

        var st = new ScanDeepState
        {
            Options = options, Step = step, Start = start, End = end,
            BaseScanned = resumed ? _session.DeepScannedBytes : 0,
            BaseZero = resumed ? _session.ZeroBytes : 0,
        };
        _session.DeepScanNextOffset = pos;

        status.SetPhase("Deep scan", Math.Max(0, end - start));
        Interlocked.Exchange(ref status.Done, pos - start);
        status.Detail = "";
        status.AddLog(resumed
            ? $"Deep scan resumed at {Fmt.Size(pos)} (range {Fmt.Size(start)} – {Fmt.Size(end)}, step {step} B)"
            : $"Deep scan started: range {Fmt.Size(start)} – {Fmt.Size(end)}, step {step} B");

        Exception? failure = null;
        try
        {
            PrepareDeepScan(st, ctl, status);
            RunPass(st, pos, ctl, status);
            _session.DeepScanNextOffset = -1;
            _session.DeepScanDone = true;
            Interlocked.Exchange(ref status.Done, end - start);
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        // Finish (also when cancelled): record counters, then turn collected MFT records into folders/files.
        _session.DeepScannedBytes = st.BaseScanned + st.ScannedLocal;
        _session.ZeroBytes = st.BaseZero + st.ZeroLocal;
        status.ScannedBytes = _session.DeepScannedBytes;
        status.ZeroBytes = _session.ZeroBytes;

        if (failure is not DeviceLostException)
        {
            // After a cancel the user's control is already cancelled; use a fresh one so the found records are not lost.
            using var fresh = failure is OperationCanceledException ? new OperationControl() : null;
            try { ProcessOrphans(fresh ?? ctl, status); }
            catch (OperationCanceledException) when (failure != null) { }
            catch (Exception ex) when (ScanHelpers.IsRecoverable(ex))
            {
                Interlocked.Increment(ref status.Errors);
                status.AddLog($"Organizing lost MFT records failed: {ex.Message}");
            }
        }

        if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();

        status.AddLog($"Deep scan finished: {st.CarvedFound} carved files, {st.MftFound} old MFT records, {st.PartitionsFound} lost partitions found");
        if (_session.DeepScannedBytes > 0 && _session.ZeroBytes * 2 > _session.DeepScannedBytes)
        {
            int pct = (int)(_session.ZeroBytes * 100 / _session.DeepScannedBytes);
            status.AddLog($"Deep scan complete: {pct}% of scanned area is empty (all zeros) — on SSDs this usually means TRIM erased it");
        }
        status.Phase = "Deep scan complete";
    }

    private void PrepareDeepScan(ScanDeepState st, OperationControl ctl, OperationStatus status)
    {
        var opt = st.Options;
        List<PartitionInfo> parts;
        lock (_session.Partitions) parts = new List<PartitionInfo>(_session.Partitions);
        foreach (var p in parts)
        {
            ctl.Checkpoint();
            if (p.FileSystem != FsType.Ntfs) continue;
            AddMftSkip(st, p.Offset);
        }

        var snap = _session.Snapshot();
        foreach (var it in snap)
        {
            long o = it.FirstDataOffset;
            if (o >= 0) st.KnownStarts.Add(o);
            if (it.IsDirectory && it.Source == FileSource.Virtual)
            {
                if (it.ParentId < 0 && it.Name == CarvedRootName) st.CarvedRootId = it.Id;
            }
        }
        if (st.CarvedRootId >= 0)
            foreach (var it in snap)
                if (it.IsDirectory && it.Source == FileSource.Virtual && it.ParentId == st.CarvedRootId)
                    st.CarvedFolders.TryAdd(it.Name, it.Id);

        st.Sink = new ScanKnownStartSink(_session, st.KnownStarts);
        if (opt.Carve) st.Carver = new Carver(_disk, opt.CarveExtensions);
    }

    private void AddMftSkip(ScanDeepState st, long partitionOffset)
    {
        try
        {
            var v = NtfsVolume.TryOpen(_disk, partitionOffset);
            if (v != null) AddMftSkip(st, v);
        }
        catch (Exception ex) when (ScanHelpers.IsRecoverable(ex)) { }
    }

    private static void AddMftSkip(ScanDeepState st, NtfsVolume v)
    {
        foreach (var (off, len) in v.MftExtents) st.MftSkip.Add(off, len);
    }

    // ---- sequential pass with read-ahead ----------------------------------------------------------------
    private void RunPass(ScanDeepState st, long pos, OperationControl ctl, OperationStatus status)
    {
        if (pos >= st.End) return;
        using var free = new BlockingCollection<byte[]>(BufferCount);
        using var filled = new BlockingCollection<ScanChunk>(BufferCount);
        for (int i = 0; i < BufferCount; i++) free.Add(new byte[ChunkBytes + Lookahead]);
        using var pcts = CancellationTokenSource.CreateLinkedTokenSource(ctl.Token);
        var disk = _disk;
        long end = st.End;
        var producer = Task.Run(() => ScanProduce(disk, pos, end, free, filled, pcts.Token));
        bool sawLast = false;
        try
        {
            foreach (var chunk in filled.GetConsumingEnumerable(pcts.Token))
            {
                if (chunk.Error != null) ExceptionDispatchInfo.Capture(chunk.Error).Throw();
                if (chunk.Last) sawLast = true;
                ProcessChunk(st, chunk, ctl, status);
                free.Add(chunk.Buf, pcts.Token);
            }
            // the producer stops silently when cancelled: never report a truncated pass as complete
            if (!sawLast) ctl.Token.ThrowIfCancellationRequested();
        }
        finally
        {
            pcts.Cancel();
            try { producer.Wait(); } catch { }
        }
    }

    private static void ScanProduce(IDiskReader disk, long pos, long end, BlockingCollection<byte[]> free,
                                    BlockingCollection<ScanChunk> filled, CancellationToken tok)
    {
        try
        {
            for (long p = pos; p < end; p += ChunkBytes)
            {
                byte[] buf = free.Take(tok);
                int len = (int)Math.Min(ChunkBytes, end - p);
                int want = (int)Math.Max(0, Math.Min((long)len + Lookahead, disk.Length - p));
                if (want < len) len = want;
                int got = 0;
                try { got = disk.Read(p, buf.AsSpan(0, want)); }
                catch (DeviceLostException) { throw; }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    got = 0; // unreadable chunk is treated as empty; scanning continues
                }
                if (got < 0) got = 0;
                if (got < want) Array.Clear(buf, got, want - got);
                filled.Add(new ScanChunk { Buf = buf, Pos = p, Len = len, Valid = want, Last = p + ChunkBytes >= end }, tok);
            }
        }
        catch (OperationCanceledException) when (tok.IsCancellationRequested) { }
        catch (Exception ex)
        {
            try { filled.Add(new ScanChunk { Error = ex }, tok); } catch (OperationCanceledException) { }
        }
        finally
        {
            try { filled.CompleteAdding(); } catch (ObjectDisposedException) { }
        }
    }

    private void ProcessChunk(ScanDeepState st, ScanChunk chunk, OperationControl ctl, OperationStatus status)
    {
        var opt = st.Options;
        int step = (int)st.Step;
        byte[] buf = chunk.Buf;

        _session.DeepScanNextOffset = chunk.Pos;
        ctl.Checkpoint();
        Interlocked.Exchange(ref status.Done, chunk.Pos - st.Start);
        status.CurrentOffset = chunk.Pos;
        status.BadSectors = _disk.BadSectorCount;

        int i = 0;
        try
        {
        for (; i < chunk.Len; i += step)
        {
            long p = chunk.Pos + i;
            _session.DeepScanNextOffset = p;
            if ((++st.Tick & 511) == 0)
            {
                ctl.Checkpoint();
                status.CurrentOffset = p;
                Interlocked.Exchange(ref status.Done, p - st.Start);
                status.ScannedBytes = st.BaseScanned + st.ScannedLocal + i;
                status.ZeroBytes = st.BaseZero + st.ZeroLocal;
            }

            int avail = chunk.Valid - i;
            if (avail <= 0) break;
            var head = new ReadOnlySpan<byte>(buf, i, avail);
            int zl = Math.Min(step, avail);

            // a. empty block
            if (head.Slice(0, zl).IndexOfAnyExcept((byte)0) < 0) { st.ZeroLocal += zl; continue; }

            // inside the MFT of a known NTFS volume: file-record data only, never carve or look for volumes there
            if (st.MftSkip.Contains(p)) continue;

            // b. boot sector of a lost partition
            if (opt.SearchLostPartitions && avail >= 512 && head[510] == 0x55 && head[511] == 0xAA)
            {
                try { CheckBootSector(st, p, head.Slice(0, Math.Min(avail, 4096)), ctl, status); }
                catch (Exception ex) when (ScanHelpers.IsRecoverable(ex))
                {
                    Interlocked.Increment(ref status.Errors);
                    status.AddLog($"Boot sector at {Fmt.Size(p)}: {ex.Message} — continuing");
                }
            }

            // c. NTFS MFT record
            if (opt.FindMftRecords && avail >= 4 && head[0] == (byte)'F' && head[1] == (byte)'I' && head[2] == (byte)'L' && head[3] == (byte)'E'
                )
            {
                try
                {
                    int n = MftRecordParser.GetRecordSize(head);
                    if (n > 0 && head.Length >= n)
                    {
                        var rec = MftRecordParser.Parse(head.Slice(0, n));
                        if (rec != null && rec.Name != null)
                        {
                            var pend = new PendingMftRecord { DeviceOffset = p, Record = rec };
                            lock (_session.PendingMftRecords) _session.PendingMftRecords.Add(pend);
                            st.MftFound++;
                        }
                    }
                }
                catch (Exception ex) when (ScanHelpers.IsRecoverable(ex)) { }
                continue; // never carve at a FILE record
            }

            // d. carving
            if (st.Carver != null && p >= st.CarveSkipUntil && !(opt.SkipKnownFiles && st.KnownStarts.Contains(p)))
            {
                CarveHit? hit = null;
                try { hit = st.Carver.TryCarve(p, head); }
                catch (Exception ex) when (ScanHelpers.IsRecoverable(ex)) { }
                if (hit != null) EmitCarved(st, p, hit);
            }
        }

        }
        finally
        {
            // positions before i were fully processed (also when cancelled mid-chunk): keep counters and resume offset consistent
            st.ScannedLocal += Math.Min(i, chunk.Len);
        }
        _session.DeepScanNextOffset = chunk.Pos + chunk.Len;
        _session.DeepScannedBytes = st.BaseScanned + st.ScannedLocal;
        _session.ZeroBytes = st.BaseZero + st.ZeroLocal;
        status.ScannedBytes = _session.DeepScannedBytes;
        status.ZeroBytes = _session.ZeroBytes;
        Interlocked.Exchange(ref status.Done, chunk.Pos + chunk.Len - st.Start);
    }

    // ---- carving ----------------------------------------------------------------------------------------
    private void EmitCarved(ScanDeepState st, long p, CarveHit hit)
    {
        long size = Math.Min(hit.Size, _disk.Length - p);
        if (size <= 0) return;

        // an earlier hit of unknown size is cut where this one begins
        var open = st.OpenItem;
        if (open != null && st.OpenStart + open.Size > p)
        {
            long ns = p - st.OpenStart;
            if (ns > 0)
            {
                long delta = ns - open.Size;
                open.Size = ns;
                open.Runs = new[] { new DataRun(st.OpenStart, ns) };
                _session.AdjustFileBytes(delta);
            }
        }
        st.OpenItem = null;

        string ext = (hit.Extension ?? "").Trim().TrimStart('.');
        if (ext.Length == 0) ext = "bin";
        long ticks = hit.TimestampUtc is DateTime t && t.Year >= 1970 && t.Year <= 2100 ? t.ToUniversalTime().Ticks : 0;
        var item = new RecoveredItem
        {
            Id = _session.NewId(),
            ParentId = EnsureCarvedFolder(st, hit.Category),
            Name = $"file_{p / 512:D10}.{ext}",
            Size = size,
            Runs = new[] { new DataRun(p, size) },
            IsDeleted = true,
            Source = FileSource.Carved,
            Category = hit.Category,
            Quality = Recoverability.Unknown,
            CreatedUtcTicks = ticks,
            ModifiedUtcTicks = ticks,
            Note = hit.Description,
        };
        st.Sink.Add(item);
        st.CarvedFound++;
        if (hit.SizeIsExact) st.CarveSkipUntil = ScanHelpers.AlignUp(p + size, st.Step);
        else { st.OpenItem = item; st.OpenStart = p; }
    }

    private long EnsureCarvedFolder(ScanDeepState st, FileCategory cat)
    {
        if (st.CarvedRootId < 0)
        {
            var root = new RecoveredItem
            {
                Id = _session.NewId(), ParentId = -1, Name = CarvedRootName, IsDirectory = true, Source = FileSource.Virtual,
            };
            _session.Add(root);
            st.CarvedRootId = root.Id;
        }
        string name = FileTypes.CategoryName(cat);
        if (!st.CarvedFolders.TryGetValue(name, out long id))
        {
            var f = new RecoveredItem
            {
                Id = _session.NewId(), ParentId = st.CarvedRootId, Name = name, IsDirectory = true, Source = FileSource.Virtual,
            };
            _session.Add(f);
            id = f.Id;
            st.CarvedFolders[name] = id;
        }
        return id;
    }

    // ---- lost partitions found by boot sector ---------------------------------------------------------
    private void CheckBootSector(ScanDeepState st, long p, ReadOnlySpan<byte> sector, OperationControl ctl, OperationStatus status)
    {
        var info = FsDetector.ParseBootSector(sector);
        if (info == null) return;
        if (info.Type is not (FsType.Ntfs or FsType.Fat12 or FsType.Fat16 or FsType.Fat32 or FsType.ExFat)) return;
        int bps = info.BytesPerSector;
        if (bps < 512 || bps > 65536) return;

        long back = info.Type switch
        {
            FsType.Ntfs => info.TotalSectors > 0 && info.TotalSectors < (long.MaxValue / bps) ? info.TotalSectors * bps : 0,
            FsType.ExFat => 12L * bps,
            FsType.Fat32 => 6L * bps,
            _ => 0,
        };
        long backupStart = back > 0 && p - back >= 0 ? p - back : -1;

        // A boot sector that is the backup copy of an already known volume, or lies inside one, is not a new partition.
        if (backupStart >= 0 && IsScanned(backupStart)) return;
        if (InsideScannedPartition(p)) return;

        var candidates = new List<(long Start, BootSectorInfo? Boot)> { (p, null) };
        if (backupStart >= 0) candidates.Add((backupStart, info));

        foreach (var (s, boot) in candidates)
        {
            if (IsScanned(s)) continue;
            if (!st.TriedBoot.Add(s)) continue;
            ctl.Checkpoint();
            var vol = FileSystemFactory.TryOpen(_disk, s, boot);
            if (vol == null) continue;
            RegisterFoundVolume(st, s, vol, ctl, status);
            return;
        }
    }

    private bool InsideScannedPartition(long p)
    {
        List<PartitionInfo> parts;
        lock (_session.Partitions) parts = new List<PartitionInfo>(_session.Partitions);
        foreach (var q in parts)
            if (p > q.Offset && p < q.Offset + q.Length && IsScanned(q.Offset)) return true;
        return false;
    }

    private void RegisterFoundVolume(ScanDeepState st, long s, IFileSystemVolume vol, OperationControl ctl, OperationStatus status)
    {
        PartitionInfo part;
        int idx;
        lock (_session.Partitions)
        {
            idx = _session.Partitions.FindIndex(x => x.Offset == s);
            if (idx >= 0) part = _session.Partitions[idx];
            else
            {
                part = new PartitionInfo
                {
                    Scheme = "Found", TypeName = $"{FsNames.Of(vol.Type)} (found by deep scan)", IsLost = true,
                    Offset = s, Length = vol.Length,
                };
                _session.Partitions.Add(part);
                idx = _session.Partitions.Count - 1;
                part.Index = idx + 1;
            }
            part.FileSystem = vol.Type;
            if (!string.IsNullOrEmpty(vol.Label)) part.Label = vol.Label;
            if (part.Length <= 0) part.Length = vol.Length;
        }
        st.PartitionsFound++;
        status.AddLog($"Found lost partition {part.Index}: {FsNames.Of(vol.Type)} at {Fmt.Size(s)}, {Fmt.Size(part.Length)}");
        if (vol is NtfsVolume nv) AddMftSkip(st, nv);
        EnumeratePartition(idx, part, vol, st.Sink, ctl, status);
        // enumeration changed the status phase; restore the deep-scan progress display
        status.Phase = "Deep scan";
        status.Unit = "bytes";
        Interlocked.Exchange(ref status.Total, Math.Max(0, st.End - st.Start));
        Interlocked.Exchange(ref status.Done, Math.Max(0, s - st.Start));
    }

    // ---- orphan MFT records ---------------------------------------------------------------------------
    private void ProcessOrphans(OperationControl ctl, OperationStatus status)
    {
        List<PendingMftRecord> pending;
        lock (_session.PendingMftRecords)
        {
            pending = new List<PendingMftRecord>(_session.PendingMftRecords);
            _session.PendingMftRecords.Clear();
        }
        if (pending.Count == 0) return;

        status.SetPhase("Organizing lost MFT records", pending.Count, "records");
        List<(int Idx, PartitionInfo P)> ntfs = new();
        lock (_session.Partitions)
            for (int i = 0; i < _session.Partitions.Count; i++)
                if (_session.Partitions[i].FileSystem == FsType.Ntfs) ntfs.Add((i, _session.Partitions[i]));

        var groups = new Dictionary<int, List<PendingMftRecord>>();
        var unknown = new List<PendingMftRecord>();
        foreach (var rec in pending)
        {
            int g = -1;
            for (int k = 0; k < ntfs.Count; k++)
            {
                var q = ntfs[k].P;
                if (rec.DeviceOffset >= q.Offset && rec.DeviceOffset < q.Offset + q.Length) { g = k; break; }
            }
            if (g < 0) { unknown.Add(rec); continue; }
            if (!groups.TryGetValue(g, out var l)) groups[g] = l = new List<PendingMftRecord>();
            l.Add(rec);
        }

        List<RecoveredItem>? snap = null;
        foreach (var (g, recs) in groups.OrderBy(x => x.Key))
        {
            ctl.Checkpoint();
            var (idx, p) = ntfs[g];
            try
            {
                int cluster = 0;
                try { cluster = NtfsVolume.TryOpen(_disk, p.Offset)?.ClusterSize ?? 0; }
                catch (Exception ex) when (ScanHelpers.IsRecoverable(ex)) { }
                if (cluster <= 0)
                {
                    try { cluster = FsDetector.Probe(_disk, p.Offset)?.ClusterSize ?? 0; }
                    catch (Exception ex) when (ScanHelpers.IsRecoverable(ex)) { }
                }
                if (cluster <= 0)
                {
                    cluster = 4096;
                    status.AddLog($"Partition {p.Index}: cluster size unknown, assuming 4096 for old MFT records");
                }
                long rootId = FindOrCreateRoot($"Lost files – old MFT records (partition {p.Index})", ref snap);
                status.AddLog($"Partition {p.Index}: processing {recs.Count} old MFT records");
                NtfsVolume.EmitOrphans(_disk, recs, p.Offset, p.Length, cluster, _session, rootId, idx, ctl, status);
            }
            catch (Exception ex) when (ScanHelpers.IsRecoverable(ex))
            {
                Interlocked.Increment(ref status.Errors);
                status.AddLog($"Partition {p.Index}: old MFT records could not be processed: {ex.Message}");
            }
        }

        if (unknown.Count > 0)
        {
            ctl.Checkpoint();
            try
            {
                long rootId = FindOrCreateRoot("Lost files – MFT records (partition unknown)", ref snap);
                status.AddLog($"Processing {unknown.Count} MFT records outside any known NTFS partition");
                NtfsVolume.EmitOrphans(_disk, unknown, -1, _disk.Length, 4096, _session, rootId, -1, ctl, status);
            }
            catch (Exception ex) when (ScanHelpers.IsRecoverable(ex))
            {
                Interlocked.Increment(ref status.Errors);
                status.AddLog($"MFT records outside known partitions could not be processed: {ex.Message}");
            }
        }
    }

    private long FindOrCreateRoot(string name, ref List<RecoveredItem>? snap)
    {
        snap ??= _session.Snapshot();
        foreach (var it in snap)
            if (it.IsDirectory && it.ParentId < 0 && it.Source == FileSource.Virtual && it.Name == name) return it.Id;
        var root = new RecoveredItem
        {
            Id = _session.NewId(), ParentId = -1, Name = name, IsDirectory = true, Source = FileSource.Virtual,
        };
        _session.Add(root);
        snap.Add(root);
        return root.Id;
    }
}
