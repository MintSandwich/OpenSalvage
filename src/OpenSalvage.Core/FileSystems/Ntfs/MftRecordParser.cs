// M2 - NTFS MFT record parser (also used by the deep scan on raw sectors, so it is fast and allocation-light).
using System.Buffers.Binary;
using System.Text;

namespace OpenSalvage.Core.FileSystems.Ntfs;

public static class MftRecordParser
{
    /// <summary>1024/2048/4096 when <paramref name="header"/> starts with a plausible "FILE" record header, else 0.</summary>
    public static int GetRecordSize(ReadOnlySpan<byte> header)
    {
        if (header.Length < 0x30) return 0;
        if (BinaryPrimitives.ReadUInt32LittleEndian(header) != 0x454C4946) return 0;   // "FILE"
        uint alloc = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(0x1C));
        if (alloc != 1024 && alloc != 2048 && alloc != 4096) return 0;
        int size = (int)alloc;
        int usaOff = BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(4));
        int usaCnt = BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(6));
        if (usaOff < 0x28 || usaOff >= 0x200 || (usaOff & 1) != 0) return 0;
        if (usaCnt != size / 512 + 1) return 0;
        if (usaOff + usaCnt * 2 > size) return 0;
        int first = BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(0x14));
        if (first < 0x30 || first >= size || (first & 7) != 0) return 0;
        uint used = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(0x18));
        if (used > alloc) return 0;
        return size;
    }

    /// <summary>Parses one MFT record (fixups are applied to a private copy). Returns null for an invalid or torn record. Never throws.</summary>
    public static MftRecordInfo? Parse(ReadOnlySpan<byte> record) => ParseCore(record, out _);

    /// <summary>As <see cref="Parse"/>; <paramref name="runsMalformed"/> reports a damaged run list / implausible sizes in the unnamed $DATA.</summary>
    internal static MftRecordInfo? ParseCore(ReadOnlySpan<byte> record, out bool runsMalformed)
    {
        runsMalformed = false;
        try
        {
            int size = GetRecordSize(record);
            if (size == 0 || record.Length < size) return null;
            Span<byte> storage = stackalloc byte[4096];
            Span<byte> buf = storage.Slice(0, size);
            if (!NtfsRaw.ApplyFixups(record, size, buf)) return null;
            return ParseFixed(buf, size, out runsMalformed);
        }
        catch (Exception)
        {
            runsMalformed = false;
            return null;
        }
    }

    private static MftRecordInfo? ParseFixed(ReadOnlySpan<byte> buf, int size, out bool runsMalformed)
    {
        runsMalformed = false;
        ushort flags = NtfsRaw.U16(buf, 0x16);
        int used = (int)Math.Min(NtfsRaw.U32(buf, 0x18), (uint)size);
        int first = NtfsRaw.U16(buf, 0x14);
        if (used < first + 8) return null;

        var info = new MftRecordInfo
        {
            InUse = (flags & 1) != 0,
            IsDirectory = (flags & 2) != 0,
            Sequence = NtfsRaw.U16(buf, 0x10),
            BaseRecordRef = NtfsRaw.U64(buf, 0x20),
        };
        if (NtfsRaw.U16(buf, 4) >= 0x30) info.RecordNumber = NtfsRaw.U32(buf, 0x2C);

        long siCreated = 0, siModified = 0, fnCreated = 0, fnModified = 0;
        bool haveSi = false, haveData = false;
        int bestRank = -1;
        bool bad = false;

        int off = first;
        for (int guard = 0; guard < 512; guard++)
        {
            if (!NtfsRaw.TryReadAttr(buf, used, off, out var a)) break;
            switch (a.Type)
            {
                case NtfsRaw.AttrStdInfo:
                    if (!a.NonResident && !haveSi)
                    {
                        long vl = NtfsRaw.U32(buf, a.Offset + 0x10);
                        int vo = NtfsRaw.U16(buf, a.Offset + 0x14);
                        if (vl >= 16 && vo + vl <= a.Length)
                        {
                            siCreated = NtfsRaw.I64(buf, a.Offset + vo);
                            siModified = NtfsRaw.I64(buf, a.Offset + vo + 8);
                            haveSi = true;
                        }
                    }
                    break;

                case NtfsRaw.AttrList:
                    info.HasAttributeList = true;
                    break;

                case NtfsRaw.AttrFileName:
                    if (!a.NonResident)
                    {
                        long vl = NtfsRaw.U32(buf, a.Offset + 0x10);
                        int vo = NtfsRaw.U16(buf, a.Offset + 0x14);
                        if (vl < 0x42 || vo + vl > a.Length) break;
                        int v = a.Offset + vo;
                        int nameLen = buf[v + 0x40];
                        int ns = buf[v + 0x41];
                        if (nameLen == 0 || 0x42 + nameLen * 2 > vl || ns > 3) break;
                        if ((NtfsRaw.U32(buf, v + 0x38) & 0x10000000) != 0) info.IsDirectory = true;
                        int rank = ns == 1 || ns == 3 ? 3 : ns == 0 ? 2 : 1;   // Win32 / Win32&DOS > POSIX > DOS
                        if (rank > bestRank)
                        {
                            bestRank = rank;
                            info.Name = Encoding.Unicode.GetString(buf.Slice(v + 0x42, nameLen * 2));
                            info.ParentRef = NtfsRaw.U64(buf, v);
                            fnCreated = NtfsRaw.I64(buf, v + 8);
                            fnModified = NtfsRaw.I64(buf, v + 0x10);
                        }
                    }
                    break;

                case NtfsRaw.AttrData:
                    if (a.NameLength != 0 || haveData) break;   // alternate data stream / duplicate: ignore
                    if (!a.NonResident)
                    {
                        long vl = NtfsRaw.U32(buf, a.Offset + 0x10);
                        int vo = NtfsRaw.U16(buf, a.Offset + 0x14);
                        if (vo + vl > a.Length || vo < 0x18) break;
                        haveData = true;
                        info.HasData = true;
                        info.DataSize = vl;
                        info.ValidLength = vl;
                        info.AllocatedSize = vl;
                        int n = (int)Math.Min(vl, size);
                        info.ResidentData = n == 0 ? Array.Empty<byte>() : buf.Slice(a.Offset + vo, n).ToArray();
                    }
                    else
                    {
                        haveData = true;
                        info.HasData = true;
                        ulong sv = NtfsRaw.U64(buf, a.Offset + 0x10);
                        long startVcn = sv > (ulong)(1L << 56) ? 0 : (long)sv;
                        if (sv > (ulong)(1L << 56)) bad = true;
                        info.DataStartVcn = startVcn;
                        info.Compressed = (a.Flags & 0x0001) != 0;
                        info.Encrypted = (a.Flags & 0x4000) != 0;
                        info.Sparse = (a.Flags & 0x8000) != 0;
                        info.CompressionUnitExponent = NtfsRaw.U16(buf, a.Offset + 0x22);
                        int ro = NtfsRaw.U16(buf, a.Offset + 0x20);
                        var runs = new List<(long Lcn, long Clusters)>();
                        if (ro < 0x40 || ro >= a.Length) bad = true;
                        else if (!NtfsRaw.DecodeRuns(buf.Slice(a.Offset + ro, a.Length - ro), runs)) bad = true;
                        info.Runs = runs;
                        if (startVcn == 0)
                        {
                            ulong alloc = NtfsRaw.U64(buf, a.Offset + 0x28);
                            ulong dsz = NtfsRaw.U64(buf, a.Offset + 0x30);
                            ulong init = NtfsRaw.U64(buf, a.Offset + 0x38);
                            const ulong Max = 1UL << 62;
                            if (dsz > Max || alloc > Max) { bad = true; dsz = 0; if (alloc > Max) alloc = 0; }
                            if (init > dsz) init = dsz;
                            info.DataSize = (long)dsz;
                            info.AllocatedSize = (long)alloc;
                            info.ValidLength = (long)init;
                        }
                    }
                    break;
            }
            off += a.Length;
        }

        info.CreatedUtcTicks = TimeUtil.FromFileTime(haveSi ? siCreated : fnCreated);
        info.ModifiedUtcTicks = TimeUtil.FromFileTime(haveSi ? siModified : fnModified);
        if (info.CreatedUtcTicks == 0 && fnCreated != 0) info.CreatedUtcTicks = TimeUtil.FromFileTime(fnCreated);
        if (info.ModifiedUtcTicks == 0 && fnModified != 0) info.ModifiedUtcTicks = TimeUtil.FromFileTime(fnModified);
        runsMalformed = bad;
        return info;
    }
}
