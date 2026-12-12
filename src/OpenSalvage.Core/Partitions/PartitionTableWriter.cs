// Plans a new GPT / MBR that points at lost partitions (undo "diskpart clean"). See docs/M9-restore-table.md.
// This file only builds and validates plans (reads only). The bytes are written by PartitionTableRestorer.
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using OpenSalvage.Core.IO;

namespace OpenSalvage.Core.Partitions;

public enum TableStyle { Gpt, Mbr }
public enum RestorePartType { BasicData, EfiSystem, Recovery }

public sealed class RestoreEntry
{
    public long Offset;
    public long Length;
    public FsType FileSystem;
    public string? Label;
    public RestorePartType Type = RestorePartType.BasicData;

    public static RestoreEntry From(PartitionInfo p) =>
        new() { Offset = p.Offset, Length = p.Length, FileSystem = p.FileSystem, Label = p.Label };
}

public sealed class PlannedWrite
{
    public long Offset;
    public byte[] Data = Array.Empty<byte>();
    public string What = "";
}

public sealed class RestorePlan
{
    public string TargetPath = "";
    public bool IsDevice;
    public long DiskLength;
    public int SectorSize;
    public TableStyle Style;
    public Guid DiskGuid;
    public uint MbrSignature;
    public List<RestoreEntry> Entries = new();
    public List<PlannedWrite> Writes = new();
    public int NonEmptyTargetSectors;
    public bool ExistingTableRecognized;
    public byte[] BeforeSha256 = Array.Empty<byte>();
    public List<string> Warnings = new();

    public long TotalBytes { get { long t = 0; foreach (var w in Writes) t += w.Data.Length; return t; } }
    public bool RequiresForce => NonEmptyTargetSectors > 0 && !ExistingTableRecognized;

    public string Describe()
    {
        int s = Math.Max(1, SectorSize);
        var sb = new StringBuilder();
        sb.AppendLine($"Target: {TargetPath} ({Fmt.Size(DiskLength)}, {s} bytes per sector)");
        sb.AppendLine($"New partition table: {(Style == TableStyle.Gpt ? "GPT" : "MBR")}");
        sb.AppendLine($"Partitions ({Entries.Count}):");
        for (int i = 0; i < Entries.Count; i++)
        {
            var e = Entries[i];
            sb.AppendLine($"  {i + 1}. {FsNames.Of(e.FileSystem)}{(string.IsNullOrEmpty(e.Label) ? "" : $" \"{e.Label}\"")}, {Fmt.Size(e.Length)}, " +
                          $"starts at sector {e.Offset / s} ({Fmt.Size(e.Offset)}), type: {PartitionTableWriter.TypeName(e.Type)}");
        }
        long startSectors = 0, endSectors = 0;
        foreach (var w in Writes)
        {
            long n = w.Data.Length / s;
            if (w.Offset < DiskLength / 2) startSectors += n; else endSectors += n;
        }
        sb.AppendLine("Sectors that will be written:");
        foreach (var w in Writes)
            sb.AppendLine($"  {w.What}: {w.Data.Length / s} sector(s) at sector {w.Offset / s} (byte offset {w.Offset})");
        sb.AppendLine($"In total {startSectors} sector(s) at the start and {endSectors} at the end of the disk, {Fmt.Size(TotalBytes)}. " +
                      "Nothing inside your partitions is changed.");
        if (NonEmptyTargetSectors > 0)
            sb.AppendLine($"{NonEmptyTargetSectors} of these sectors currently contain data" +
                          (ExistingTableRecognized ? " (an empty partition table), which is saved in the backup." : " that is not a recognised empty partition table."));
        foreach (var w in Warnings) sb.AppendLine("Warning: " + w);
        return sb.ToString().TrimEnd();
    }
}

public static class PartitionTableWriter
{
    public static readonly Guid BasicDataType = new("EBD0A0A2-B9E5-4433-87C0-68B6B72699C7");
    public static readonly Guid EfiSystemType = new("C12A7328-F81F-11D2-BA4B-00A0C93EC93B");
    public static readonly Guid RecoveryType = new("DE94BBA4-06D1-4D40-A16A-BFD50179D6AC");
    public static readonly Guid MsReservedType = new("E3C9E316-0B5C-4DB8-817D-F92DF00215AE");

    const int MaxGptEntries = 128;
    const int GptEntrySize = 128;
    const int GptArrayBytes = MaxGptEntries * GptEntrySize;
    const long EfiMaxBytes = 1L << 30;

    internal static string TypeName(RestorePartType t) => t switch
    {
        RestorePartType.EfiSystem => "EFI system partition",
        RestorePartType.Recovery => "Windows recovery",
        _ => "Basic data",
    };

    // ------------------------------------------------------------------ candidates / suggestions

    public static List<PartitionInfo> Candidates(IEnumerable<PartitionInfo> partitions)
    {
        var byOffset = new Dictionary<long, PartitionInfo>();
        foreach (var p in partitions)
        {
            if (p == null || !FsNames.IsSupported(p.FileSystem) || p.Length <= 0 || p.Offset < 0) continue;
            if (!byOffset.TryGetValue(p.Offset, out var cur) ||
                (cur.IsLost && !p.IsLost) || (cur.IsLost == p.IsLost && p.Length > cur.Length))
                byOffset[p.Offset] = p;
        }
        var list = new List<PartitionInfo>(byOffset.Values);
        list.Sort((a, b) => a.Offset.CompareTo(b.Offset));
        return list;
    }

    public static List<PartitionInfo> DefaultSelection(IReadOnlyList<PartitionInfo> candidates)
    {
        var sel = new List<PartitionInfo>();
        long end = 0;
        foreach (var p in candidates.OrderBy(c => c.Offset))
        {
            if (p.Offset < end) continue;
            sel.Add(p);
            end = p.Offset + p.Length;
        }
        return sel;
    }

    public static RestorePartType SuggestType(IDiskReader disk, PartitionInfo p)
    {
        try
        {
            if (p.FileSystem is not (FsType.Fat12 or FsType.Fat16 or FsType.Fat32) || p.Length > EfiMaxBytes) return RestorePartType.BasicData;
            var bs = FsDetector.Probe(disk, p.Offset);
            if (bs == null || bs.Type != p.FileSystem || bs.BytesPerSector < 512 || bs.SectorsPerCluster <= 0) return RestorePartType.BasicData;
            long bps = bs.BytesPerSector;
            long dataStart = p.Offset + (bs.ReservedSectors + (long)bs.NumFats * bs.SectorsPerFat) * bps;
            long rootOff; int rootLen;
            if (bs.Type == FsType.Fat32)
            {
                if (bs.RootCluster < 2) return RestorePartType.BasicData;
                rootOff = dataStart + (bs.RootCluster - 2L) * bs.ClusterSize;
                rootLen = (int)Math.Min(bs.ClusterSize, 64 * 1024);
            }
            else
            {
                rootOff = dataStart;
                rootLen = (int)Math.Min(bs.RootEntryCount * 32L, 64 * 1024);
            }
            if (rootLen < 32 || rootOff < 0 || rootOff + rootLen > disk.Length) return RestorePartType.BasicData;
            var buf = new byte[rootLen];
            if (disk.Read(rootOff, buf) < rootLen) return RestorePartType.BasicData;
            for (int i = 0; i + 32 <= buf.Length; i += 32)
            {
                if (buf[i] == 0) break;
                if (buf[i] == 0xE5 || buf[i + 11] == 0x0F || (buf[i + 11] & 0x10) == 0) continue;
                if (buf.AsSpan(i, 11).SequenceEqual("EFI        "u8)) return RestorePartType.EfiSystem;
            }
        }
        catch (Exception ex) when (ex is IOException and not DeviceLostException or ArgumentException or OverflowException) { }
        return RestorePartType.BasicData;
    }

    public static TableStyle SuggestStyle(long diskLength, int sectorSize, IReadOnlyList<RestoreEntry> entries)
    {
        if (Validate(diskLength, sectorSize, TableStyle.Gpt, entries) == null) return TableStyle.Gpt;
        if (Validate(diskLength, sectorSize, TableStyle.Mbr, entries) == null) return TableStyle.Mbr;
        return TableStyle.Gpt;
    }

    // ------------------------------------------------------------------ validation

    static long RoundUp(long v, int s) => (v + s - 1) / s * s;

    /// <summary>Null when the entries can be written; otherwise a plain-language reason (never fixed silently).</summary>
    public static string? Validate(long diskLength, int sectorSize, TableStyle style, IReadOnlyList<RestoreEntry> entries)
    {
        int s = sectorSize;
        if (s < 512 || s > 4096 || (s & (s - 1)) != 0) return $"Sector size {s} is not supported (512 to 4096 bytes).";
        if (diskLength <= 0 || diskLength % s != 0) return "The disk size is not a whole number of sectors, so a partition table cannot be placed safely.";
        long n = diskLength / s;
        if (n < 4096) return "The disk is too small for a partition table.";
        if (entries == null || entries.Count == 0) return "Select at least one partition.";
        int e = GptArrayBytes / s;
        long first, lastEx;   // allowed LBA range [first, lastEx]
        if (style == TableStyle.Gpt)
        {
            if (entries.Count > MaxGptEntries) return $"A GPT holds at most {MaxGptEntries} partitions.";
            first = 2 + e; lastEx = n - 2 - e;
        }
        else
        {
            if (entries.Count > 4) return "An MBR holds at most 4 partitions. Use GPT, or select fewer partitions.";
            first = 1; lastEx = n - 1;
        }
        var sorted = entries.OrderBy(x => x.Offset).ToList();
        long prevEnd = -1;
        for (int i = 0; i < sorted.Count; i++)
        {
            var x = sorted[i];
            string name = $"{FsNames.Of(x.FileSystem)} partition at {Fmt.Size(x.Offset)}";
            if (!FsNames.IsSupported(x.FileSystem)) return $"The partition at {Fmt.Size(x.Offset)} has no supported file system (NTFS, FAT, exFAT only).";
            if (x.Offset < 0 || x.Offset % s != 0) return $"The {name} does not start on a sector boundary ({s} bytes).";
            if (x.Length <= 0) return $"The {name} has no size.";
            long startLba = x.Offset / s;
            long len = RoundUp(x.Length, s);
            long endLba = startLba + len / s - 1;
            if (startLba < first)
                return style == TableStyle.Gpt
                    ? $"The {name} starts inside the area the GPT needs at the start of the disk (first usable sector is {first})."
                    : $"The {name} starts at the very beginning of the disk, where the MBR itself lives.";
            if (endLba > lastEx)
                return style == TableStyle.Gpt
                    ? $"The {name} reaches into the area the GPT needs at the end of the disk (last usable sector is {lastEx})."
                    : $"The {name} extends beyond the end of the disk.";
            if (x.Offset < prevEnd) return $"The {name} overlaps the previous selected partition.";
            prevEnd = x.Offset + len;
            if (x.Type == RestorePartType.EfiSystem && x.FileSystem is not (FsType.Fat12 or FsType.Fat16 or FsType.Fat32))
                return $"The {name} cannot be an EFI system partition (it must be FAT).";
            if (style == TableStyle.Mbr)
            {
                if (x.Type == RestorePartType.EfiSystem) return "An EFI system partition needs a GPT partition table.";
                if (startLba > uint.MaxValue || len / s > uint.MaxValue || endLba > uint.MaxValue)
                    return $"The {name} is beyond what an MBR can address (2 TB). Use GPT.";
            }
        }
        return null;
    }

    // ------------------------------------------------------------------ layout helpers

    internal static int EntrySectors(int s) => GptArrayBytes / s;

    /// <summary>The only byte ranges [start, end) a table of this style may ever touch.</summary>
    internal static List<(long Start, long End)> TableRegions(TableStyle style, long length, int s)
    {
        var r = new List<(long, long)>();
        if (style == TableStyle.Mbr) { r.Add((0, s)); return r; }
        long n = length / s; int e = EntrySectors(s);
        r.Add((0, (2L + e) * s));
        r.Add(((n - 1 - e) * s, n * s));
        return r;
    }

    // ------------------------------------------------------------------ current-table checks (rule 2)

    /// <summary>Null when the disk currently has no partitions (except Microsoft reserved) and the table area is readable.</summary>
    internal static string? CheckCurrentTable(IDiskReader disk, TableStyle style)
    {
        long bad0 = disk.BadSectorCount;
        List<PartitionInfo> parts;
        try { parts = PartitionReader.Read(disk); }
        catch (Exception ex) when (ex is IOException and not DeviceLostException)
        {
            return "The disk could not be read: " + ex.Message;
        }
        if (disk.BadSectorCount != bad0) return "The start or end of the disk could not be read (read error). Nothing was changed.";
        if (disk is DiskReader dr)
        {
            foreach (var (bs, bl) in dr.BadRanges)
                foreach (var (rs, re) in TableRegions(style, disk.Length, disk.SectorSize))
                    if (bs < re && bs + bl > rs)
                        return "Part of the area where the partition table is stored cannot be read (read error). Nothing was changed.";
        }
        var data = parts.Where(p => !p.TypeName.Equals("Microsoft reserved", StringComparison.OrdinalIgnoreCase)).ToList();
        if (data.Any(p => p.Scheme == "Whole device"))
            return "This disk holds a file system from its very first sector (no partition table). Writing a table would destroy that file system, so it is refused.";
        if (data.Count > 0)
            return $"This disk already has a partition table with {data.Count} partition(s). Restoring a table is only for a disk that was cleaned (empty table). Nothing was changed.";
        return null;
    }

    // ------------------------------------------------------------------ planning

    public static RestorePlan BuildPlan(IDiskReader disk, TableStyle style, IReadOnlyList<RestoreEntry> entries,
        Guid? diskGuid = null, uint? mbrSignature = null)
    {
        if (disk == null) throw new ArgumentNullException(nameof(disk));
        string? perr = SectorTarget.CheckPath(disk.Path, out bool isDevice);
        if (perr != null) throw new InvalidOperationException(perr);
        if (isDevice != disk.IsDevice) throw new InvalidOperationException("The source type does not match its path; refusing.");
        int s = isDevice ? disk.SectorSize : 512;
        long len = disk.Length;
        string? verr = Validate(len, s, style, entries);
        if (verr != null) throw new InvalidOperationException(verr);
        string? cerr = CheckCurrentTable(disk, style);
        if (cerr != null) throw new InvalidOperationException(cerr);

        var plan = new RestorePlan
        {
            TargetPath = disk.Path, IsDevice = isDevice, DiskLength = len, SectorSize = s, Style = style,
            DiskGuid = diskGuid ?? Guid.NewGuid(),
        };
        uint sig = mbrSignature ?? 0;
        while (sig == 0) sig = BitConverter.ToUInt32(RandomNumberGenerator.GetBytes(4));
        plan.MbrSignature = sig;

        // entries: sorted, lengths rounded UP to whole sectors, file systems verified
        foreach (var x in entries.OrderBy(x => x.Offset))
        {
            var c = new RestoreEntry { Offset = x.Offset, Length = RoundUp(x.Length, s), FileSystem = x.FileSystem, Label = x.Label, Type = x.Type };
            var bs = FsDetector.Probe(disk, c.Offset);
            if (bs == null || bs.Type != c.FileSystem)
                throw new InvalidOperationException($"No {FsNames.Of(c.FileSystem)} file system was found at {Fmt.Size(c.Offset)} (offset {c.Offset}). The partition list may be out of date; scan again.");
            if (bs.VolumeBytes > c.Length)
                throw new InvalidOperationException($"The {FsNames.Of(c.FileSystem)} file system at {Fmt.Size(c.Offset)} is {Fmt.Size(bs.VolumeBytes)} but the partition would be only {Fmt.Size(c.Length)}; it would be cut off, so this is refused.");
            if (bs.Type == FsType.Ntfs && bs.VolumeBytes + bs.BytesPerSector > c.Length)
                plan.Warnings.Add($"The NTFS partition at {Fmt.Size(c.Offset)} has no room for the backup boot sector after the volume; Windows may ask to repair it.");
            if (bs.BytesPerSector != 0 && bs.BytesPerSector % s != 0)
                plan.Warnings.Add($"The file system at {Fmt.Size(c.Offset)} uses {bs.BytesPerSector}-byte sectors but the disk uses {s}; Windows may not be able to mount it.");
            plan.Entries.Add(c);
        }

        plan.Writes = style == TableStyle.Gpt
            ? BuildGpt(len, s, plan.Entries, plan.DiskGuid)
            : BuildMbr(len, s, plan.Entries, sig, ReadChecked(disk, 0, s));

        // current bytes of every write range
        long bad1 = disk.BadSectorCount;
        var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        int nonEmpty = 0;
        var regionNonEmpty = new bool[2]; // [0] primary/LBA0 area beyond LBA0, [1] backup area
        foreach (var w in plan.Writes)
        {
            var cur = ReadChecked(disk, w.Offset, w.Data.Length);
            sha.AppendData(cur);
            for (int o = 0; o < cur.Length; o += s)
            {
                if (IsZero(cur.AsSpan(o, s))) continue;
                nonEmpty++;
                long at = w.Offset + o;
                if (at >= len / 2) regionNonEmpty[1] = true; else if (at >= s) regionNonEmpty[0] = true;
            }
        }
        if (disk.BadSectorCount != bad1) throw new InvalidOperationException("The partition-table area could not be read (read error). Nothing was changed.");
        plan.NonEmptyTargetSectors = nonEmpty;
        plan.BeforeSha256 = sha.GetHashAndReset();

        var lba0 = ReadChecked(disk, 0, s);
        // LBA 0 counts as "an empty partition table" only when it is all zero, or has the 55AA signature with no partition
        // entries at all (boot code alone is fine), or holds exactly one protective (0xEE) entry and nothing else.
        bool has55AA = lba0[510] == 0x55 && lba0[511] == 0xAA;
        bool entriesEmpty = IsZero(lba0.AsSpan(446, 64));
        int protective = 0, otherEntries = 0;
        for (int e = 0; e < 4; e++)
        {
            var ent = lba0.AsSpan(446 + e * 16, 16);
            if (IsZero(ent)) continue;
            if (ent[4] == 0xEE) protective++; else otherEntries++;
        }
        bool mbrLike = has55AA && (entriesEmpty || (protective == 1 && otherEntries == 0));
        bool gptFront = HasGptSignature(disk, s, 1), gptBack = HasGptSignature(disk, s, len / s - 1);
        if (style == TableStyle.Mbr && (gptFront || gptBack))
            throw new InvalidOperationException("The disk still holds an old (empty) GPT header, which Windows would use instead of an MBR. Choose GPT.");
        bool nonLba0 = !IsZero(lba0) && !mbrLike;
        plan.ExistingTableRecognized = !nonLba0 && (!regionNonEmpty[0] || gptFront) && (!regionNonEmpty[1] || gptBack);
        if (nonEmpty == 0) plan.ExistingTableRecognized = true;
        return plan;
    }

    static bool HasGptSignature(IDiskReader disk, int s, long lba)
    {
        var b = new byte[8];
        return lba >= 1 && (lba + 1) * s <= disk.Length && disk.Read(lba * s, b) == 8 && b.AsSpan().SequenceEqual("EFI PART"u8);
    }

    static byte[] ReadChecked(IDiskReader disk, long offset, int length)
    {
        var b = new byte[length];
        if (disk.Read(offset, b) < length) throw new InvalidOperationException("The partition-table area could not be read completely. Nothing was changed.");
        return b;
    }

    internal static bool IsZero(ReadOnlySpan<byte> b)
    {
        foreach (byte x in b) if (x != 0) return false;
        return true;
    }

    // ------------------------------------------------------------------ GPT

    static (Guid Type, ulong Attr, string Name) GptTypeOf(RestorePartType t) => t switch
    {
        RestorePartType.EfiSystem => (EfiSystemType, 0UL, "EFI system partition"),
        RestorePartType.Recovery => (RecoveryType, 0x8000000000000001UL, "Basic data partition"),
        _ => (BasicDataType, 0UL, "Basic data partition"),
    };

    static List<PlannedWrite> BuildGpt(long length, int s, List<RestoreEntry> entries, Guid diskGuid)
    {
        long n = length / s; int e = EntrySectors(s);
        var arr = new byte[GptArrayBytes];
        for (int i = 0; i < entries.Count; i++)
        {
            var x = entries[i];
            var (type, attr, name) = GptTypeOf(x.Type);
            var d = arr.AsSpan(i * GptEntrySize, GptEntrySize);
            type.ToByteArray().CopyTo(d);
            Guid.NewGuid().ToByteArray().CopyTo(d[16..]);
            BinaryPrimitives.WriteUInt64LittleEndian(d[32..], (ulong)(x.Offset / s));
            BinaryPrimitives.WriteUInt64LittleEndian(d[40..], (ulong)((x.Offset + x.Length) / s - 1));
            BinaryPrimitives.WriteUInt64LittleEndian(d[48..], attr);
            Encoding.Unicode.GetBytes(name, d.Slice(56, 72));
        }
        uint arrCrc = Crc32.Compute(arr);
        byte[] Header(long my, long alt, long entriesLba)
        {
            var h = new byte[s];
            "EFI PART"u8.CopyTo(h);
            BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(8), 0x00010000);
            BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(12), 92);
            BinaryPrimitives.WriteInt64LittleEndian(h.AsSpan(24), my);
            BinaryPrimitives.WriteInt64LittleEndian(h.AsSpan(32), alt);
            BinaryPrimitives.WriteInt64LittleEndian(h.AsSpan(40), 2 + e);
            BinaryPrimitives.WriteInt64LittleEndian(h.AsSpan(48), n - 2 - e);
            diskGuid.ToByteArray().CopyTo(h, 56);
            BinaryPrimitives.WriteInt64LittleEndian(h.AsSpan(72), entriesLba);
            BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(80), MaxGptEntries);
            BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(84), GptEntrySize);
            BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(88), arrCrc);
            BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(16), Crc32.Compute(h.AsSpan(0, 92)));
            return h;
        }
        var prot = new byte[s];
        prot[446 + 1] = 0x00; prot[446 + 2] = 0x02; prot[446 + 3] = 0x00;
        prot[446 + 4] = 0xEE;
        prot[446 + 5] = 0xFF; prot[446 + 6] = 0xFF; prot[446 + 7] = 0xFF;
        BinaryPrimitives.WriteUInt32LittleEndian(prot.AsSpan(446 + 8), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(prot.AsSpan(446 + 12), (uint)Math.Min(n - 1, (long)uint.MaxValue));
        prot[510] = 0x55; prot[511] = 0xAA;

        return new List<PlannedWrite>
        {
            new() { Offset = (n - 1 - e) * s, Data = arr, What = "GPT backup partition entries" },
            new() { Offset = (n - 1) * s, Data = Header(n - 1, 1, n - 1 - e), What = "GPT backup header" },
            new() { Offset = 2L * s, Data = (byte[])arr.Clone(), What = "GPT primary partition entries" },
            new() { Offset = 1L * s, Data = Header(1, n - 1, 2), What = "GPT primary header" },
            new() { Offset = 0, Data = prot, What = "Protective MBR" },
        };
    }

    // ------------------------------------------------------------------ MBR

    static byte MbrType(RestoreEntry x) => x.Type == RestorePartType.Recovery ? (byte)0x27 : x.FileSystem switch
    {
        FsType.Fat32 => (byte)0x0C,
        FsType.Fat16 => (byte)0x0E,
        FsType.Fat12 => (byte)0x01,
        _ => (byte)0x07,
    };

    static void Chs(long lba, Span<byte> d)
    {
        long cyl = lba / (255 * 63);
        if (cyl >= 1024) { d[0] = 0xFE; d[1] = 0xFF; d[2] = 0xFF; return; }
        int head = (int)(lba / 63 % 255), sec = (int)(lba % 63 + 1);
        d[0] = (byte)head;
        d[1] = (byte)((sec & 0x3F) | (int)((cyl >> 2) & 0xC0));
        d[2] = (byte)(cyl & 0xFF);
    }

    static List<PlannedWrite> BuildMbr(long length, int s, List<RestoreEntry> entries, uint sig, byte[] current)
    {
        var sec = new byte[s];
        if (s > 512) current.AsSpan(512).CopyTo(sec.AsSpan(512));
        BinaryPrimitives.WriteUInt32LittleEndian(sec.AsSpan(440), sig);
        for (int i = 0; i < entries.Count; i++)
        {
            var x = entries[i];
            long start = x.Offset / s, count = x.Length / s;
            var r = sec.AsSpan(446 + i * 16, 16);
            r[0] = 0;
            Chs(start, r.Slice(1, 3));
            r[4] = MbrType(x);
            Chs(start + count - 1, r.Slice(5, 3));
            BinaryPrimitives.WriteUInt32LittleEndian(r[8..], (uint)start);
            BinaryPrimitives.WriteUInt32LittleEndian(r[12..], (uint)count);
        }
        sec[510] = 0x55; sec[511] = 0xAA;
        return new List<PlannedWrite> { new() { Offset = 0, Data = sec, What = "MBR (partition table sector)" } };
    }
}
