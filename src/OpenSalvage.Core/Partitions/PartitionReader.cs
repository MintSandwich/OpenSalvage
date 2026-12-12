// Reads GPT / MBR (incl. extended partition chains) partition tables. Never throws for corrupt tables.
using System.Buffers.Binary;
using System.Text;

namespace OpenSalvage.Core.Partitions;

public static class PartitionReader
{
    static readonly Dictionary<Guid, string> GptNames = new()
    {
        [new Guid("EBD0A0A2-B9E5-4433-87C0-68B6B72699C7")] = "Basic data",
        [new Guid("C12A7328-F81F-11D2-BA4B-00A0C93EC93B")] = "EFI System",
        [new Guid("E3C9E316-0B5C-4DB8-817D-F92DF00215AE")] = "Microsoft reserved",
        [new Guid("DE94BBA4-06D1-4D40-A16A-BFD50179D6AC")] = "Windows recovery",
        [new Guid("0FC63DAF-8483-4772-8E79-3D69D8477DE4")] = "Linux filesystem",
        [new Guid("7C3457EF-0000-11AA-AA11-00306543ECAC")] = "Apple APFS",
        [new Guid("48465300-0000-11AA-AA11-00306543ECAC")] = "Apple HFS+",
        [new Guid("5808C8AA-7E8F-42E0-85D2-E1E90434CFB3")] = "LDM metadata",
        [new Guid("AF9B60A0-1431-4F62-BC68-3311714A69AD")] = "LDM data",
        [new Guid("E75CAF8F-F680-4CEE-AFA3-B001E56EFC2D")] = "Storage Spaces",
    };

    static string MbrTypeName(byte t) => t switch
    {
        0x01 => "MBR 0x01 (FAT12)",
        0x04 or 0x06 or 0x0E => $"MBR 0x{t:X2} (FAT16)",
        0x0B or 0x0C => $"MBR 0x{t:X2} (FAT32)",
        0x07 => "MBR 0x07 (NTFS/exFAT)",
        0x27 => "MBR 0x27 (Recovery)",
        0x83 => "MBR 0x83 (Linux)",
        0x82 => "MBR 0x82 (Linux swap)",
        0xAF => "MBR 0xAF (HFS+)",
        0xEE => "MBR 0xEE (GPT protective)",
        _ => $"MBR 0x{t:X2}",
    };

    public static List<PartitionInfo> Read(IDiskReader disk)
    {
        var result = new List<PartitionInfo>();
        try
        {
            ReadCore(disk, result);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not DeviceLostException)
        {
            // corrupt table: keep whatever was parsed
        }
        // finalize
        var final = new List<PartitionInfo>(result.Count);
        long diskLen = disk.Length;
        foreach (var p in result)
        {
            if (p.Offset < 0 || p.Offset >= diskLen) continue;
            if (p.Length <= 0 || p.Length > diskLen - p.Offset) p.Length = Math.Max(0, diskLen - p.Offset);
            if (p.Length == 0) continue;
            final.Add(p);
        }
        for (int i = 0; i < final.Count; i++)
        {
            var p = final[i];
            p.Index = i + 1;
            BootSectorInfo? bs = null;
            try { bs = FsDetector.Probe(disk, p.Offset); }
            catch (Exception ex) when (ex is not OperationCanceledException and not DeviceLostException) { }
            p.FileSystem = bs?.Type ?? FsType.Unknown;
            p.Label = bs?.Label;
        }
        return final;
    }

    static void ReadCore(IDiskReader disk, List<PartitionInfo> result)
    {
        var lba0 = new byte[512];
        if (disk.Read(0, lba0) < 512) return;
        bool mbrSig = lba0[510] == 0x55 && lba0[511] == 0xAA;

        // GPT (also tries 4096-byte sectors for USB bridges / images of 4Kn disks)
        var sizes = new List<int>();
        foreach (int s in new[] { disk.SectorSize, 512, 4096 })
            if (s >= 512 && s <= 65536 && !sizes.Contains(s)) sizes.Add(s);
        foreach (int ss in sizes)
        {
            var gpt = TryReadGpt(disk, ss, out bool found);
            if (found) { result.AddRange(gpt); return; }
        }

        // whole-device file system (no partition table at all)
        if (FsDetector.ParseBootSector(lba0) != null)
        {
            result.Add(new PartitionInfo { Offset = 0, Length = disk.Length, Scheme = "Whole device", TypeName = "Whole device" });
            return;
        }

        if (!mbrSig) return;
        ReadMbr(disk, lba0, result);
    }

    // ------------------------------------------------------------------ GPT

    static List<PartitionInfo> TryReadGpt(IDiskReader disk, int ss, out bool found)
    {
        found = false;
        var result = new List<PartitionInfo>();
        long lastLba = disk.Length / ss - 1;
        var hdr = new byte[ss];

        // candidates: primary strict, backup strict, primary lenient, backup lenient
        for (int attempt = 0; attempt < 4; attempt++)
        {
            bool backup = (attempt & 1) == 1;
            bool strict = attempt < 2;
            long lba = backup ? lastLba : 1;
            if (lba < 1 || lba * ss + ss > disk.Length) continue;
            if (disk.Read(lba * ss, hdr) < ss) continue;
            if (!hdr.AsSpan(0, 8).SequenceEqual("EFI PART"u8)) continue;
            uint hdrSize = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(12));
            if (hdrSize < 92 || hdrSize > ss) continue;
            if (strict)
            {
                uint stored = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(16));
                var copy = hdr.AsSpan(0, (int)hdrSize).ToArray();
                copy[16] = copy[17] = copy[18] = copy[19] = 0;
                if (Crc32(copy) != stored) continue;
            }
            ulong entriesLba = BinaryPrimitives.ReadUInt64LittleEndian(hdr.AsSpan(72));
            uint count = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(80));
            uint entrySize = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(84));
            if (count > 1024 || entrySize < 128 || entrySize > 4096 || entrySize % 8 != 0) continue;
            if (entriesLba == 0 || entriesLba > (ulong)(disk.Length / ss)) continue;
            long total = (long)count * entrySize;
            if (total == 0) { found = true; return result; }
            var table = new byte[total];
            if (disk.Read((long)entriesLba * ss, table) < total) continue;

            var parsed = new List<PartitionInfo>();
            for (int i = 0; i < count; i++)
            {
                var e = table.AsSpan((int)(i * entrySize), (int)entrySize);
                var guid = new Guid(e[..16]);
                if (guid == Guid.Empty) continue;
                ulong first = BinaryPrimitives.ReadUInt64LittleEndian(e[32..]);
                ulong last = BinaryPrimitives.ReadUInt64LittleEndian(e[40..]);
                if (last < first) continue;
                if (first > (ulong)(long.MaxValue / ss) || last > (ulong)(long.MaxValue / ss) - 1) continue;
                long off = (long)first * ss;
                if (off >= disk.Length) continue;
                long len = ((long)last - (long)first + 1) * ss;
                parsed.Add(new PartitionInfo
                {
                    Offset = off,
                    Length = len,
                    Scheme = "GPT",
                    TypeName = GptNames.TryGetValue(guid, out var nm) ? nm : "GPT " + guid.ToString("D").ToUpperInvariant(),
                });
            }
            result = parsed;
            found = true;
            return result;
        }
        return result;
    }

    // ------------------------------------------------------------------ MBR

    static void ReadMbr(IDiskReader disk, byte[] lba0, List<PartitionInfo> result)
    {
        int ss = Math.Max(512, disk.SectorSize);
        long diskSectors = disk.Length / ss;
        // boot flags must be 0x00 or 0x80, otherwise this is not a real partition table (random data with 55 AA)
        for (int i = 0; i < 4; i++)
        {
            byte flag = lba0[446 + i * 16];
            if (flag != 0 && flag != 0x80) return;
        }
        for (int i = 0; i < 4; i++)
        {
            var e = lba0.AsSpan(446 + i * 16, 16);
            byte type = e[4];
            long start = BinaryPrimitives.ReadUInt32LittleEndian(e[8..]);
            long sectors = BinaryPrimitives.ReadUInt32LittleEndian(e[12..]);
            if (type == 0 || sectors == 0 || type == 0xEE) continue;
            if (type is 0x05 or 0x0F or 0x85)
            {
                WalkExtended(disk, start, ss, diskSectors, result);
                continue;
            }
            if (start >= diskSectors) continue;
            result.Add(new PartitionInfo
            {
                Offset = start * ss,
                Length = sectors * ss,
                Scheme = "MBR",
                TypeName = MbrTypeName(type),
            });
        }
    }

    static void WalkExtended(IDiskReader disk, long extStart, int ss, long diskSectors, List<PartitionInfo> result)
    {
        var visited = new HashSet<long>();
        var ebr = new byte[512];
        long ebrLba = extStart;
        for (int n = 0; n < 128; n++)
        {
            if (ebrLba < 0 || ebrLba >= diskSectors || !visited.Add(ebrLba)) return;
            if (disk.Read(ebrLba * ss, ebr) < 512) return;
            if (ebr[510] != 0x55 || ebr[511] != 0xAA) return;
            var e1 = ebr.AsSpan(446, 16);
            byte t1 = e1[4];
            long s1 = BinaryPrimitives.ReadUInt32LittleEndian(e1[8..]);
            long n1 = BinaryPrimitives.ReadUInt32LittleEndian(e1[12..]);
            if (t1 != 0 && n1 != 0 && t1 is not (0x05 or 0x0F or 0x85))
            {
                long start = ebrLba + s1;
                if (start < diskSectors)
                    result.Add(new PartitionInfo
                    {
                        Offset = start * ss,
                        Length = n1 * ss,
                        Scheme = "MBR",
                        TypeName = MbrTypeName(t1),
                    });
            }
            var e2 = ebr.AsSpan(462, 16);
            byte t2 = e2[4];
            long s2 = BinaryPrimitives.ReadUInt32LittleEndian(e2[8..]);
            if (t2 is not (0x05 or 0x0F or 0x85) || s2 == 0) return;
            ebrLba = extStart + s2;
        }
    }

    // ------------------------------------------------------------------ CRC32

    static readonly uint[] CrcTable = BuildCrcTable();
    static uint[] BuildCrcTable()
    {
        var t = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            t[i] = c;
        }
        return t;
    }

    static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint c = 0xFFFFFFFF;
        foreach (byte b in data) c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        return ~c;
    }
}
