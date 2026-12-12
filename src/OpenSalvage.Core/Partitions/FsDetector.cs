// Strict boot-sector parsing / file system signature detection.
using System.Buffers.Binary;
using System.Text;

namespace OpenSalvage.Core.Partitions;

public static class FsDetector
{
    public static BootSectorInfo? ParseBootSector(ReadOnlySpan<byte> s)
    {
        if (s.Length < 512) return null;
        try
        {
            if (s.Slice(3, 8).SequenceEqual("-FVE-FS-"u8)) return new BootSectorInfo { Type = FsType.BitLocker };
            if (s.Slice(3, 4).SequenceEqual("ReFS"u8)) return new BootSectorInfo { Type = FsType.ReFS };
            if (s[510] != 0x55 || s[511] != 0xAA) return null;
            if (s.Slice(3, 8).SequenceEqual("NTFS    "u8)) return ParseNtfs(s);
            if (s.Slice(3, 8).SequenceEqual("EXFAT   "u8)) return ParseExFat(s);
            return ParseFat(s);
        }
        catch (Exception ex) when (ex is ArgumentException or OverflowException or IndexOutOfRangeException)
        {
            return null;
        }
    }

    static bool IsPow2(long v) => v > 0 && (v & (v - 1)) == 0;

    static BootSectorInfo? ParseNtfs(ReadOnlySpan<byte> s)
    {
        int bps = BinaryPrimitives.ReadUInt16LittleEndian(s[0x0B..]);
        if (bps is not (512 or 1024 or 2048 or 4096)) return null;
        int spc = s[0x0D];
        if (spc > 0x80) { int sh = 256 - spc; if (sh > 12) return null; spc = 1 << sh; } // clusters up to 2 MiB with 512-byte sectors
        if (!IsPow2(spc) || spc > 4096) return null;
        if ((long)bps * spc > (2L << 20) * 8) return null;
        long total = BinaryPrimitives.ReadInt64LittleEndian(s[0x28..]);
        if (total <= 0 || total > long.MaxValue / bps) return null;
        long mftLcn = BinaryPrimitives.ReadInt64LittleEndian(s[0x30..]);
        long mirrLcn = BinaryPrimitives.ReadInt64LittleEndian(s[0x38..]);
        int clusterSize = bps * spc;
        long volumeBytes = total * bps;
        if (mftLcn < 0 || mftLcn > volumeBytes / clusterSize) return null;
        sbyte cpr = (sbyte)s[0x40];
        long rec;
        if (cpr > 0) rec = (long)cpr * clusterSize;
        else if (cpr < 0 && cpr >= -31) rec = 1L << -cpr;
        else return null;
        if (rec is not (1024 or 2048 or 4096)) return null;
        return new BootSectorInfo
        {
            Type = FsType.Ntfs,
            BytesPerSector = bps,
            SectorsPerCluster = spc,
            TotalSectors = total,
            MftLcn = mftLcn,
            MftMirrLcn = mirrLcn,
            MftRecordSize = (int)rec,
            SerialNumber = BinaryPrimitives.ReadUInt64LittleEndian(s[0x48..]),
        };
    }

    static BootSectorInfo? ParseExFat(ReadOnlySpan<byte> s)
    {
        for (int i = 11; i < 64; i++) if (s[i] != 0) return null;
        ulong volLen = BinaryPrimitives.ReadUInt64LittleEndian(s[72..]);
        uint fatOff = BinaryPrimitives.ReadUInt32LittleEndian(s[80..]);
        uint fatLen = BinaryPrimitives.ReadUInt32LittleEndian(s[84..]);
        uint heapOff = BinaryPrimitives.ReadUInt32LittleEndian(s[88..]);
        uint clusters = BinaryPrimitives.ReadUInt32LittleEndian(s[92..]);
        uint root = BinaryPrimitives.ReadUInt32LittleEndian(s[96..]);
        uint serial = BinaryPrimitives.ReadUInt32LittleEndian(s[100..]);
        int bpsShift = s[108], spcShift = s[109], fats = s[110];
        if (bpsShift < 9 || bpsShift > 12 || bpsShift + spcShift > 25) return null;
        if (fats is not (1 or 2)) return null;
        if (volLen == 0 || volLen > (ulong)(long.MaxValue >> 13)) return null;
        if (fatOff == 0 || fatLen == 0 || heapOff == 0 || clusters == 0 || root < 2 || root > clusters + 1) return null;
        if (heapOff < fatOff) return null;
        return new BootSectorInfo
        {
            Type = FsType.ExFat,
            BytesPerSector = 1 << bpsShift,
            SectorsPerCluster = 1 << spcShift,
            TotalSectors = (long)volLen,
            FatOffsetSectors = fatOff,
            FatLengthSectors = fatLen,
            ClusterHeapOffsetSectors = heapOff,
            ClusterCount = clusters,
            RootDirCluster = root,
            SerialNumber = serial,
            NumFats = fats,
        };
    }

    static BootSectorInfo? ParseFat(ReadOnlySpan<byte> s)
    {
        if (s[0] != 0xEB && s[0] != 0xE9) return null;
        int bps = BinaryPrimitives.ReadUInt16LittleEndian(s[11..]);
        if (bps is not (512 or 1024 or 2048 or 4096)) return null;
        int spc = s[13];
        if (!IsPow2(spc) || spc > 128) return null;
        int reserved = BinaryPrimitives.ReadUInt16LittleEndian(s[14..]);
        if (reserved < 1) return null;
        int fats = s[16];
        if (fats is not (1 or 2)) return null;
        int rootEntries = BinaryPrimitives.ReadUInt16LittleEndian(s[17..]);
        long tot16 = BinaryPrimitives.ReadUInt16LittleEndian(s[19..]);
        int media = s[21];
        if (media != 0xF0 && media < 0xF8) return null;
        long fatSz16 = BinaryPrimitives.ReadUInt16LittleEndian(s[22..]);
        long tot32 = BinaryPrimitives.ReadUInt32LittleEndian(s[32..]);
        long fatSz32 = BinaryPrimitives.ReadUInt32LittleEndian(s[36..]);
        uint rootCluster = BinaryPrimitives.ReadUInt32LittleEndian(s[44..]);

        long fatSz = fatSz16 != 0 ? fatSz16 : fatSz32;
        long totSec = tot16 != 0 ? tot16 : tot32;
        if (fatSz <= 0 || totSec <= 0) return null;
        long rootDirSectors = ((long)rootEntries * 32 + bps - 1) / bps;
        long dataSec = totSec - (reserved + fats * fatSz + rootDirSectors);
        if (dataSec <= 0) return null;
        long clusters = dataSec / spc;
        FsType type;
        if (clusters < 4085) type = FsType.Fat12;
        else if (clusters < 65525) type = FsType.Fat16;
        else type = FsType.Fat32;

        bool fat32 = type == FsType.Fat32;
        if (fat32) { if (rootEntries != 0 || fatSz32 == 0) return null; }
        else if (rootEntries == 0) return null;

        string? label = ReadLabel(s.Slice(fat32 ? 71 : 43, 11));
        return new BootSectorInfo
        {
            Type = type,
            BytesPerSector = bps,
            SectorsPerCluster = spc,
            TotalSectors = totSec,
            ReservedSectors = reserved,
            NumFats = fats,
            RootEntryCount = rootEntries,
            SectorsPerFat = fatSz,
            RootCluster = fat32 ? rootCluster : 0,
            Label = label,
            SerialNumber = BinaryPrimitives.ReadUInt32LittleEndian(s[(fat32 ? 67 : 39)..]),
        };
    }

    static string? ReadLabel(ReadOnlySpan<byte> raw)
    {
        string t = Encoding.Latin1.GetString(raw).Replace('\0', ' ').Trim();
        if (t.Length == 0 || t.Equals("NO NAME", StringComparison.OrdinalIgnoreCase)) return null;
        foreach (char c in t) if (c < 0x20) return null;
        return t;
    }

    public static BootSectorInfo? Probe(IDiskReader disk, long offset)
    {
        try
        {
            if (offset < 0 || offset >= disk.Length) return null;
            int need = Math.Max(512, disk.SectorSize);
            Span<byte> buf = stackalloc byte[Math.Min(need, 8192)];
            if (disk.Read(offset, buf) < 512) return null;
            var info = ParseBootSector(buf);
            if (info != null) return info;

            // secondary signatures (type only)
            Span<byte> sb = stackalloc byte[2048];
            int n = disk.Read(offset, sb);
            if (n >= 1024 + 64)
            {
                ushort magic = BinaryPrimitives.ReadUInt16LittleEndian(sb[(1024 + 56)..]);
                uint logBlock = BinaryPrimitives.ReadUInt32LittleEndian(sb[(1024 + 24)..]);
                if (magic == 0xEF53 && logBlock <= 6) return new BootSectorInfo { Type = FsType.Ext };
                if ((sb[1024] == (byte)'H' && (sb[1025] == (byte)'+' || sb[1025] == (byte)'X')))
                    return new BootSectorInfo { Type = FsType.HfsPlus };
            }
            if (n >= 36 && sb.Slice(32, 4).SequenceEqual("NXSB"u8)) return new BootSectorInfo { Type = FsType.Apfs };
            return null;
        }
        catch (Exception ex) when (ex is IOException and not DeviceLostException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
