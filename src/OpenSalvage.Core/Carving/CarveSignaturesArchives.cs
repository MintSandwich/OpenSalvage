// M4 carving: archives and disc images (rar, 7z, gz, bz2, xz, zst, tar, cab, iso).
using System.Buffers;
using System.IO.Compression;
using static OpenSalvage.Core.Carving.CarveU;

namespace OpenSalvage.Core.Carving;

internal static partial class CarveSignatures
{
    internal static void RegisterArchives(CarveReg r)
    {
        const FileCategory A = FileCategory.Archive;
        r.T("rar", "RAR archive", A, 16 * GiB);
        r.T("7z", "7-Zip archive", A, 64 * GiB);
        r.T("gz", "GZip archive", A, 4 * GiB);
        r.T("bz2", "BZip2 archive", A, 4 * GiB);
        r.T("xz", "XZ archive", A, 4 * GiB);
        r.T("zst", "Zstandard archive", A, 16 * GiB);
        r.T("tar", "TAR archive", A, 16 * GiB);
        r.T("cab", "Cabinet archive", A, 4 * GiB);
        r.T("iso", "ISO disc image", A, 8 * GiB);

        r.S("rar", Rar, 'R');
        r.S("7z", SevenZip, '7');
        r.S("gz", Gzip, 0x1F);
        r.S("bz2", Bzip2, 'B');
        r.S("xz", Xz, 0xFD);
        r.S("zst", Zstd, 0x28);
        r.G(CarveGate.Tar257, "tar", Tar);
        r.S("cab", Cab, 'M');
        r.G(CarveGate.Iso510, "iso", Iso);
    }

    // ================================================================ RAR
    static bool RarVint(ReadOnlySpan<byte> s, ref int p, out ulong v)
    {
        v = 0;
        for (int i = 0; i < 10; i++)
        {
            if (p >= s.Length) return false;
            byte b = s[p++];
            v |= (ulong)(b & 0x7F) << (7 * i);
            if ((b & 0x80) == 0) return true;
        }
        return false;
    }

    static CarveHit? Rar(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 32 || !Has(h, 0, "Rar!\x1A\x07"u8) || !c.Enabled("rar")) return null;
        long limit = Math.Min(c.Len, pos + c.MaxOf("rar"));
        long off;
        int blocks = 0;
        bool end = false;
        if (h[6] == 0)
        {
            off = pos + 7;
            for (int guard = 0; guard < 5_000_000 && off + 7 <= limit; guard++)
            {
                var s = c.W1.At(off, 11, 16384);
                if (s.Length < 7) break;
                int crc = U16(s, 0), type = s[2], flags = U16(s, 3), hs = U16(s, 5);
                if (type < 0x72 || type > 0x7B || hs < 7 || (blocks == 0 && type != 0x73)) break;
                var full = c.W1.At(off, hs, 65536);
                if (full.Length < hs || (CarveCrc.Crc32(full[2..hs]) & 0xFFFF) != crc) break;
                ulong add = 0;
                if ((flags & 0x8000) != 0)
                {
                    if (hs < 11) break;
                    add = U32(full, 7);
                    if ((type == 0x74 || type == 0x7A) && (flags & 0x100) != 0 && hs >= 36) add |= (ulong)U32(full, 32) << 32;
                }
                ulong total = (ulong)hs + add;
                if (total > (ulong)(limit - off)) break;
                off += (long)total;
                blocks++;
                if (type == 0x7B) { end = true; break; }
            }
        }
        else if (h[6] == 1 && h[7] == 0)
        {
            off = pos + 8;
            for (int guard = 0; guard < 5_000_000 && off + 8 <= limit; guard++)
            {
                var s = c.W1.At(off, 16, 16384);
                if (s.Length < 8) break;
                uint crc = U32(s, 0);
                int p = 4;
                if (!RarVint(s, ref p, out ulong hsize) || hsize < 2 || hsize > 200000) break;
                var full = c.W1.At(off, p + (int)hsize, 65536);
                if (full.Length < p + (int)hsize || CarveCrc.Crc32(full[4..(p + (int)hsize)]) != crc) break;
                int q = p;
                if (!RarVint(full, ref q, out ulong type) || !RarVint(full, ref q, out ulong flags)) break;
                if (blocks == 0 && type != 1 && type != 4) break;
                if ((flags & 1) != 0 && !RarVint(full, ref q, out _)) break;
                ulong data = 0;
                if ((flags & 2) != 0 && !RarVint(full, ref q, out data)) break;
                ulong total = (ulong)(p + (int)hsize) + data;
                if (total > (ulong)(limit - off)) break;
                off += (long)total;
                blocks++;
                if (type == 5) { end = true; break; }
                if (type == 4) break;                       // encrypted headers: cannot walk further
            }
        }
        else return null;
        return blocks >= 1 ? c.Make(pos, "rar", off - pos, end) : null;
    }

    // ================================================================ 7z
    static CarveHit? SevenZip(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 32 || !Has(h, 0, SevenZMagic) || h[6] != 0 || h[7] > 4) return null;
        if (CarveCrc.Crc32(h.Slice(12, 20)) != U32(h, 8)) return null;
        ulong off = U64(h, 12), size = U64(h, 20);
        if (off > (1UL << 50) || size > (1UL << 40)) return null;
        return c.Make(pos, "7z", 32 + (long)off + (long)size, true);
    }

    // ================================================================ gzip (decoded once to find the exact end)
    sealed class CarveSeqStream : Stream
    {
        readonly IDiskReader _d;
        readonly long _end;
        readonly int _chunk;
        public long Next { get; private set; }
        public CarveSeqStream(IDiskReader d, long start, long end, int chunk) { _d = d; Next = start; _end = end; _chunk = chunk; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            int n = (int)Math.Min(Math.Min(buffer.Length, _chunk), _end - Next);
            if (n <= 0) return 0;
            int got = _d.Read(Next, buffer[..n]);
            if (got < 0) got = 0;
            Next += got;
            return got;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    static CarveHit? Gzip(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 32 || h[1] != 0x8B || h[2] != 8) return null;
        int fl = h[3];
        if ((fl & 0xE0) != 0 || h[8] is not (0 or 2 or 4) || (h[9] > 13 && h[9] != 255)) return null;
        int p = 10;
        if ((fl & 4) != 0) { if (p + 2 > h.Length) return null; p += 2 + U16(h, p); }
        for (int k = 0; k < 2; k++)
        {
            if ((fl & (k == 0 ? 8 : 0x10)) == 0) continue;
            if (p >= h.Length) return null;
            int z = h[p..].IndexOf((byte)0);
            if (z < 0 || z > 1024 || !IsAsciiOrHigh(h.Slice(p, z))) return null;
            p += z + 1;
        }
        if ((fl & 2) != 0) p += 2;
        if (p + 2 > h.Length || ((h[p] >> 1) & 3) == 3 || !c.Enabled("gz")) return null;
        DateTime? ts = FromUnix(U32(h, 4));
        long start = pos + p;
        long limit = Math.Min(c.Len, pos + c.MaxOf("gz"));
        var src = new CarveSeqStream(c.Disk, start, limit, 4096);
        long total = 0;
        bool finished = false;
        var buf = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            using var ds = new DeflateStream(src, CompressionMode.Decompress, leaveOpen: true);
            while (true)
            {
                int n = ds.Read(buf, 0, buf.Length);
                if (n <= 0) { finished = true; break; }
                total += n;
                if (total > GiB) break;
            }
        }
        catch (InvalidDataException) { }
        finally { ArrayPool<byte>.Shared.Return(buf); }
        long consumed = src.Next;
        if (!finished)
        {
            if (consumed - pos < 64) return null;
            return c.Make(pos, "gz", consumed - pos, false, ts);
        }
        long lo = Math.Max(start, consumed - 4096 - 12), hi = Math.Min(c.Len - 8, consumed + 16);
        if (hi >= lo && total > 0)
        {
            var t = c.W1.At(lo, (int)(hi - lo) + 8, (int)(hi - lo) + 8);
            for (int q = 0; q + 8 <= t.Length; q++)
                if (U32(t, q + 4) == (uint)total) return c.Make(pos, "gz", lo + q + 8 - pos, true, ts);
        }
        return c.Make(pos, "gz", Math.Min(consumed + 8, c.Len) - pos, false, ts);
    }

    static bool IsAsciiOrHigh(ReadOnlySpan<byte> s)
    {
        foreach (var b in s) if (b < 0x20 || b == 0x7F) return false;
        return true;
    }

    // ================================================================ bzip2
    const ulong Bz2End = 0x177245385090UL;
    static readonly byte[] Bz2Probe = BuildBz2Probe();
    static readonly SearchValues<byte> Bz2Values = SearchValues.Create(Bz2Probe);

    static byte[] BuildBz2Probe()
    {
        var t = new byte[8];
        for (int s = 0; s < 8; s++) t[s] = (byte)((Bz2End >> (32 + s)) & 0xFF);
        return t;
    }

    static CarveHit? Bzip2(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 16 || h[1] != 'Z' || h[2] != 'h' || h[3] < '1' || h[3] > '9' || !Has(h, 4, Bz2Block) || !c.Enabled("bz2")) return null;
        long limit = Math.Min(c.Len, pos + c.MaxOf("bz2"));
        long p = pos + 10;
        while (p + 16 <= limit)
        {
            int want = (int)Math.Min(Carver.BigSize, limit - p);
            var blk = c.Block(p, want);
            if (blk.Length < 16) break;
            int i = 1;
            while (i < blk.Length)
            {
                int k = blk[i..].IndexOfAny(Bz2Values);
                if (k < 0) break;
                i += k;
                int j = i - 1;
                if (j + 8 <= blk.Length)
                {
                    ulong w = B64(blk, j);
                    for (int s = 0; s < 8; s++)
                    {
                        if (Bz2Probe[s] != blk[i]) continue;
                        if (((w << s) >> 16) == Bz2End)
                            return c.Make(pos, "bz2", p + j + 10 + (s > 0 ? 1 : 0) - pos, true);
                    }
                }
                i++;
            }
            if (blk.Length < want || p + blk.Length >= limit) break;
            p += blk.Length - 16;
        }
        return c.Make(pos, "bz2", Math.Min(limit - pos, 16 * MiB), false);
    }

    // ================================================================ xz
    static CarveHit? Xz(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 32 || !Has(h, 0, XzMagic) || h[6] != 0 || (h[7] & 0xF0) != 0 || CarveCrc.Crc32(h.Slice(6, 2)) != U32(h, 8) || !c.Enabled("xz")) return null;
        long limit = Math.Min(c.Len, pos + c.MaxOf("xz"));
        long from = pos + 12;
        for (int guard = 0; guard < 1_000_000; guard++)
        {
            long q = c.IndexOf(from, limit, "YZ"u8);
            if (q < 0) break;
            long fs = q - 10;
            if (fs >= pos + 12)
            {
                var f = c.W2.At(fs, 12, 4096);
                if (f.Length >= 12 && f[8] == h[6] && f[9] == h[7] && CarveCrc.Crc32(f.Slice(4, 6)) == U32(f, 0))
                    return c.Make(pos, "xz", q + 2 - pos, true);
            }
            from = q + 1;
        }
        return c.Make(pos, "xz", Math.Min(limit - pos, 16 * MiB), false);
    }

    // ================================================================ zstd
    static CarveHit? Zstd(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 32 || !Has(h, 0, ZstdMagic) || !c.Enabled("zst")) return null;
        int fhd = h[4];
        if ((fhd & 0x08) != 0) return null;
        bool single = ((fhd >> 5) & 1) != 0, checksum = ((fhd >> 2) & 1) != 0;
        int fcs = fhd >> 6, dict = fhd & 3;
        int hdr = 5 + (single ? 0 : 1) + (dict == 0 ? 0 : dict == 1 ? 1 : dict == 2 ? 2 : 4) + (fcs == 0 ? (single ? 1 : 0) : fcs == 1 ? 2 : fcs == 2 ? 4 : 8);
        if (!single && (h[5] >> 3) > 31 + 3) return null;
        long limit = Math.Min(c.Len, pos + c.MaxOf("zst"));
        long off = pos + hdr;
        for (int guard = 0; guard < 40_000_000 && off + 3 <= limit; guard++)
        {
            var s = c.W1.At(off, 3, 65536);
            if (s.Length < 3) break;
            uint bh = (uint)(s[0] | s[1] << 8 | s[2] << 16);
            int type = (int)((bh >> 1) & 3);
            long size = bh >> 3;
            if (type == 3) break;
            off += 3 + (type == 1 ? 1 : size);
            if (off > limit) break;
            if ((bh & 1) != 0)
            {
                if (checksum) off += 4;
                return off <= limit ? c.Make(pos, "zst", off - pos, true) : null;
            }
        }
        return c.Make(pos, "zst", Math.Min(Math.Max(off, pos + hdr) - pos, limit - pos), false);
    }

    // ================================================================ tar
    static long TarOctal(ReadOnlySpan<byte> f)
    {
        if (f.Length > 0 && (f[0] & 0x80) != 0)
        {
            long v = f[0] & 0x7F;
            for (int i = 1; i < f.Length; i++) { v = (v << 8) | f[i]; if (v > (1L << 50)) return -1; }
            return v;
        }
        int p = 0;
        while (p < f.Length && f[p] == ' ') p++;
        long r = 0;
        int digits = 0;
        for (; p < f.Length && f[p] >= '0' && f[p] <= '7'; p++) { r = r * 8 + (f[p] - '0'); digits++; }
        if (digits == 0) return -1;
        while (p < f.Length && (f[p] == ' ' || f[p] == 0)) p++;
        return p == f.Length ? r : -1;
    }

    static bool TarHeaderOk(ReadOnlySpan<byte> b)
    {
        if (b.Length < 512) return false;
        long want = TarOctal(b.Slice(148, 8));
        if (want < 0) return false;
        long sum = 0;
        for (int i = 0; i < 512; i++) sum += (i >= 148 && i < 156) ? 32 : b[i];
        return sum == want;
    }

    static CarveHit? Tar(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 512 || !Has(h, 257, "ustar"u8) || !TarHeaderOk(h) || !c.Enabled("tar")) return null;
        long mt = TarOctal(h.Slice(136, 12));
        DateTime? ts = mt > 0 ? FromUnix(mt) : null;
        long limit = Math.Min(c.Len, pos + c.MaxOf("tar"));
        long off = pos;
        int entries = 0;
        bool exact = false;
        for (int guard = 0; guard < 20_000_000 && off + 512 <= limit; guard++)
        {
            var b = c.W1.At(off, 512, 65536);
            if (b.Length < 512) break;
            if (b.IndexOfAnyExcept((byte)0) < 0)
            {
                off += 512;
                var b2 = c.W1.At(off, 512, 65536);
                if (b2.Length == 512 && b2.IndexOfAnyExcept((byte)0) < 0) off += 512;
                exact = entries > 0;
                break;
            }
            if (!TarHeaderOk(b)) break;
            long size = TarOctal(b.Slice(124, 12));
            if (size < 0) break;
            byte type = b[156];
            long data = type >= '1' && type <= '6' ? 0 : size;
            long next = off + 512 + (data + 511) / 512 * 512;
            if (next > limit) { off = limit; break; }
            off = next;
            entries++;
        }
        return entries > 0 ? c.Make(pos, "tar", off - pos, exact, ts) : null;
    }

    // ================================================================ cab
    static CarveHit? Cab(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 36 || !Has(h, 0, "MSCF"u8) || U32(h, 4) != 0 || U32(h, 12) != 0 || U32(h, 20) != 0 || h[24] != 3 || h[25] != 1) return null;
        uint cb = U32(h, 8), coff = U32(h, 16);
        if (cb < 36 || coff < 36 || coff >= cb || U16(h, 26) == 0 || U16(h, 28) == 0) return null;
        long size = cb;
        if ((U16(h, 30) & 4) != 0 && h.Length >= 52)
        {
            // Authenticode-signed cabinets keep the signature after cbCabinet; its offset/size live in the reserve area
            int rl = U16(h, 36);
            if (rl >= 12 && U32(h, 40) == 0x00100000 && U32(h, 44) == cb) size = Math.Max(size, (long)U32(h, 44) + U32(h, 48));
        }
        return c.Make(pos, "cab", size, true);
    }

    // ================================================================ iso9660 (primary volume descriptor at +0x8000)
    static CarveHit? Iso(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (pos + 0x8000 + 2048 > c.Len) return null;
        var s = c.W1.At(pos + 0x8000, 2048, 8192);
        if (s.Length < 2048 || s[0] != 1 || !Has(s, 1, "CD001"u8) || s[6] != 1) return null;
        uint vss = U32(s, 0x50);
        ushort lbs = U16(s, 0x80);
        if (vss < 18 || B32(s, 0x54) != vss || B16(s, 0x82) != lbs || lbs is not (512 or 1024 or 2048 or 4096)) return null;
        return c.Make(pos, "iso", (long)vss * lbs, true);
    }
}
