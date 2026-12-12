// Quickly looks for NTFS/FAT/exFAT volumes that are missing from the partition table (a few hundred small reads).
using System.Buffers.Binary;

namespace OpenSalvage.Core.Partitions;

public static class LostPartitionProbe
{
    const long MiB = 1L << 20;
    const int MaxCandidates = 8192;

    public static List<PartitionInfo> Probe(IDiskReader disk, IReadOnlyList<PartitionInfo> known, OperationControl? ctl = null)
    {
        var found = new List<PartitionInfo>();
        long diskLen = disk.Length;
        if (diskLen < 4096) return found;
        int sec = Math.Max(512, disk.SectorSize);
        var buf = new byte[Math.Min(Math.Max(sec, 512), 8192)];

        var pending = new SortedSet<long>();
        var done = new HashSet<long>();
        int added = 0;
        void AddCand(long off)
        {
            if (off < 0 || off >= diskLen || off % 512 != 0 || done.Contains(off) || added >= MaxCandidates) return;
            if (pending.Add(off)) added++;
        }
        void AddAround(long end)
        {
            AddCand(end);
            long up = (end + MiB - 1) / MiB;
            // after a gap (MSR, recovery, extended-partition header): next MiB boundaries and the classic 63/128/2048-sector offsets
            for (int k = 0; k <= 20; k++) AddCand((up + k) * MiB);
            AddCand(end + 63L * 512);
            AddCand(end + 128L * 512);
            AddCand(end + 2048L * 512);
        }

        foreach (long lba in new long[] { 63, 128, 2048, 4096 }) AddCand(lba * 512);
        long scanEnd = Math.Min(2048 * MiB, diskLen);
        for (long o = MiB; o < scanEnd; o += MiB) AddCand(o);
        foreach (var k in known) AddAround(k.Offset + k.Length);

        var implied = new List<(long Start, BootSectorInfo Boot)>();

        // backup NTFS boot sectors: last sector of the disk and last sector before each known partition's end
        var backupSet = new HashSet<long>();
        var backupPositions = new List<long>();
        void AddBackup(long p) { if (p > 0 && backupSet.Add(p)) backupPositions.Add(p); }
        foreach (int sz in BackupSectorSizes(sec))
        {
            AddBackup(diskLen / sz * sz - sz);
            foreach (var k in known)
            {
                long end = k.Offset + k.Length;
                if (end > sz && end <= diskLen) AddBackup(end - sz);
            }
            // a partition ending just before the GPT backup area (e.g. Recovery) keeps its backup boot sector outside the zeroed last MiB
            long e0 = (diskLen - 33L * 512) / MiB * MiB;
            for (int k = 0; k < 4; k++)
            {
                long pe = e0 - k * MiB;
                if (pe > sz) AddBackup(pe - sz);
            }
            long e1 = diskLen / MiB * MiB;
            if (e1 > sz) AddBackup(e1 - sz);
        }
        foreach (long pos in backupPositions)
        {
            ctl?.Checkpoint();
            var b = ReadBoot(disk, pos, buf);
            if (b is { Type: FsType.Ntfs })
            {
                long start = pos - b.TotalSectors * b.BytesPerSector;
                if (start >= 0 && start % 512 == 0) implied.Add((start, b));
            }
        }

        foreach (var (start, boot) in implied)
        {
            ctl?.Checkpoint();
            var real = ReadBoot(disk, start, buf);
            TryAccept(real is { Type: FsType.Ntfs } ? real : boot, start);
        }

        int guard = 0;
        while (pending.Count > 0 && guard++ < MaxCandidates * 2)
        {
            long off = pending.Min;
            pending.Remove(off);
            if (!done.Add(off)) continue;
            ctl?.Checkpoint();
            if (SkipOffset(off)) continue;

            var b = ReadBoot(disk, off, buf);
            if (b == null || !Supported(b.Type))
            {
                // damaged boot sector: look for the backup copies of FAT32 (sector 6) / exFAT (sector 12)
                b = null;
                foreach (int bs in BackupSectorSizes(sec))
                {
                    ctl?.Checkpoint();
                    var c32 = ReadBoot(disk, off + 6L * bs, buf);
                    if (c32 is { Type: FsType.Fat32 } && c32.BytesPerSector == bs) { b = c32; break; }
                    var cex = ReadBoot(disk, off + 12L * bs, buf);
                    if (cex is { Type: FsType.ExFat } && cex.BytesPerSector == bs) { b = cex; break; }
                }
            }
            if (b != null) TryAccept(b, off);
        }

        found.Sort((a, c) => a.Offset.CompareTo(c.Offset));
        int nextIndex = Math.Max(known.Count, 0);
        foreach (var k in known) nextIndex = Math.Max(nextIndex, k.Index);
        foreach (var f in found) f.Index = ++nextIndex;
        return found;

        // -------- local helpers --------
        bool SkipOffset(long off)
        {
            foreach (var k in known)
            {
                if (off == k.Offset) return true;
                if (off > k.Offset && off < k.Offset + k.Length && FsNames.IsSupported(k.FileSystem)) return true;
            }
            foreach (var f in found)
            {
                if (off == f.Offset) return true;
                if (off > f.Offset && off < f.Offset + f.Length) return true;
            }
            return false;
        }

        void TryAccept(BootSectorInfo b, long off)
        {
            if (!Supported(b.Type) || SkipOffset(off)) return;
            long vb = b.VolumeBytes;
            if (vb <= 0 || vb > diskLen - off + MiB) return;
            long len = vb + (b.Type == FsType.Ntfs ? b.BytesPerSector : 0);
            if (len > diskLen - off) len = diskLen - off;
            found.Add(new PartitionInfo
            {
                Index = 0,
                Offset = off,
                Length = len,
                Scheme = "Found",
                TypeName = "Lost " + FsNames.Of(b.Type) + " volume",
                FileSystem = b.Type,
                Label = b.Label,
                IsLost = true,
            });
            done.Add(off);
            AddAround(off + len);
        }
    }

    static IEnumerable<int> BackupSectorSizes(int sec)
    {
        yield return 512;
        yield return 4096;
        if (sec != 512 && sec != 4096) yield return sec;
    }

    static bool Supported(FsType t) => t is FsType.Ntfs or FsType.Fat12 or FsType.Fat16 or FsType.Fat32 or FsType.ExFat;

    static BootSectorInfo? ReadBoot(IDiskReader disk, long offset, byte[] buf)
    {
        try
        {
            if (offset < 0 || offset + 512 > disk.Length) return null;
            int want = (int)Math.Min(buf.Length, disk.Length - offset);
            if (want < 512) return null;
            if (disk.Read(offset, buf.AsSpan(0, want)) < 512) return null;
            return FsDetector.ParseBootSector(buf.AsSpan(0, 512));
        }
        catch (Exception ex) when (ex is IOException and not DeviceLostException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
