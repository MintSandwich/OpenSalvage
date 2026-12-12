// M4 carving: image formats (jpg png gif bmp tiff + camera raws, raf, ico/cur, psd/psb, jp2, xcf, wmf, emf).
using static OpenSalvage.Core.Carving.CarveU;

namespace OpenSalvage.Core.Carving;

internal static partial class CarveSignatures
{
    internal static void RegisterImages(CarveReg r)
    {
        const FileCategory I = FileCategory.Image;
        r.T("jpg", "JPEG image", I, 128 * MiB);
        r.T("png", "PNG image", I, 256 * MiB);
        r.T("gif", "GIF image", I, 64 * MiB);
        r.T("bmp", "Bitmap image", I, 256 * MiB);
        r.T("tif", "TIFF image", I, 512 * MiB);
        r.T("cr2", "Canon RAW (CR2)", I, 256 * MiB);
        r.T("nef", "Nikon RAW (NEF)", I, 256 * MiB);
        r.T("arw", "Sony RAW (ARW)", I, 256 * MiB);
        r.T("dng", "Adobe DNG raw image", I, 512 * MiB);
        r.T("orf", "Olympus RAW (ORF)", I, 256 * MiB);
        r.T("rw2", "Panasonic RAW (RW2)", I, 256 * MiB);
        r.T("pef", "Pentax RAW (PEF)", I, 256 * MiB);
        r.T("raf", "Fujifilm RAW (RAF)", I, 256 * MiB);
        r.T("webp", "WebP image", I, 256 * MiB);
        r.T("heic", "HEIC/HEIF image", I, 256 * MiB);
        r.T("avif", "AVIF image", I, 256 * MiB);
        r.T("cr3", "Canon RAW (CR3)", I, 512 * MiB);
        r.T("ico", "Windows icon", I, 4 * MiB);
        r.T("cur", "Windows cursor", I, 4 * MiB);
        r.T("psd", "Photoshop document", I, 2 * GiB);
        r.T("psb", "Photoshop large document", I, 2 * GiB);
        r.T("svg", "SVG vector image", I, 32 * MiB);
        r.T("jp2", "JPEG 2000 image", I, 256 * MiB);
        r.T("xcf", "GIMP image", I, 256 * MiB);
        r.T("eps", "Encapsulated PostScript", I, 256 * MiB);
        r.T("wmf", "Windows metafile", I, 64 * MiB);
        r.T("emf", "Enhanced metafile", I, 64 * MiB);

        r.S("jpg", Jpeg, 0xFF);
        r.S("png", Png, 0x89);
        r.S("gif", Gif, 'G');
        r.S("bmp", Bmp, 'B');
        r.S("tif cr2 nef arw dng orf rw2 pef", TiffFamily, 'I', 'M');
        r.S("raf", Raf, 'F');
        r.S("ico cur", Ico, 0x00);
        r.S("psd psb", Psd, '8');
        r.S("jp2", Jp2, 0x00);
        r.S("xcf", Xcf, 'g');
        r.S("wmf", Wmf, 0xD7);
        r.S("emf", Emf, 0x01);
    }

    // ================================================================ JPEG
    static bool JpegMarkerOk(byte m) =>
        (m >= 0xC0 && m <= 0xCF && m != 0xC8) || m == 0xDB || (m >= 0xDC && m <= 0xDF) || (m >= 0xE0 && m <= 0xEF) || m == 0xFE || m == 0xDA;

    static bool JpegIsSof(byte m) => m >= 0xC0 && m <= 0xCF && m != 0xC4 && m != 0xC8 && m != 0xCC;

    static CarveHit? Jpeg(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h[1] != 0xD8 || h[2] != 0xFF || !JpegMarkerOk(h[3]) || h[3] == 0xDA) return null;
        if (!c.Enabled("jpg")) return null;
        long limit = Math.Min(c.Len, pos + c.MaxOf("jpg"));
        long off = pos + 2;
        bool sof = false, sos = false, exifDone = false;
        DateTime? ts = null;
        for (int guard = 0; guard < 400000; guard++)
        {
            if (off >= limit) return sos ? c.Make(pos, "jpg", limit - pos, false, ts) : null;
            var s = c.W1.At(off, 12, 65536 + 16);
            if (s.Length < 4 || s[0] != 0xFF) return sos ? c.Make(pos, "jpg", off - pos, false, ts) : null;
            byte m = s[1];
            if (m == 0xFF) { off++; continue; }
            if (m == 0xD9) return sos ? c.Make(pos, "jpg", off + 2 - pos, true, ts) : null;
            if (!JpegMarkerOk(m)) return sos ? c.Make(pos, "jpg", off - pos, false, ts) : null;
            int len = (s[2] << 8) | s[3];
            if (len < 2) return sos ? c.Make(pos, "jpg", off - pos, false, ts) : null;
            if (m == 0xDA)
            {
                if (!sof) return null;
                long q = JpegScan(c, off + 2 + len, limit, out byte mk);
                sos = true;
                if (q < 0) return c.Make(pos, "jpg", limit - pos, false, ts);
                if (mk == 0xD9) return c.Make(pos, "jpg", q + 2 - pos, true, ts);
                if (!JpegMarkerOk(mk)) return c.Make(pos, "jpg", q - pos, false, ts);
                off = q;
                continue;
            }
            if (JpegIsSof(m))
            {
                if (len < 8 || s.Length < 9) return sos ? c.Make(pos, "jpg", off - pos, false, ts) : null;
                int prec = s[4], hh = (s[5] << 8) | s[6], ww = (s[7] << 8) | s[8];
                if (prec < 2 || prec > 16 || hh == 0 || ww == 0) return sos ? c.Make(pos, "jpg", off - pos, false, ts) : null;
                sof = true;
            }
            else if (m == 0xE1 && !exifDone)
            {
                exifDone = true;
                if (len >= 20)
                {
                    var seg = c.W1.At(off + 4, len - 2, 65536 + 16);
                    if (seg.Length >= 14 && Has(seg, 0, "Exif\0\0"u8)) ts = ExifTime(seg[6..]);
                }
            }
            off += 2 + len;
        }
        return sos ? c.Make(pos, "jpg", off - pos, false, ts) : null;
    }

    /// <summary>Scans entropy-coded data for the next real marker. Returns the offset of its 0xFF byte or -1.</summary>
    static long JpegScan(Carver c, long from, long limit, out byte marker)
    {
        marker = 0;
        long p = from;
        while (p < limit)
        {
            int want = (int)Math.Min(Carver.BigSize, limit - p);
            var blk = c.Block(p, want);
            if (blk.Length < 2) return -1;
            int i = 0;
            while (true)
            {
                int k = blk[i..].IndexOf((byte)0xFF);
                if (k < 0) { p += blk.Length; break; }
                i += k;
                if (i + 1 >= blk.Length)
                {
                    if (blk.Length < want) return -1;      // device end
                    p += i;                                 // restart the block at the lone 0xFF
                    break;
                }
                byte b = blk[i + 1];
                if (b == 0 || (b >= 0xD0 && b <= 0xD7)) { i += 2; continue; }
                if (b == 0xFF) { i++; continue; }
                marker = b;
                return p + i;
            }
        }
        return -1;
    }

    static int ExifTypeSize(int t) => t switch { 1 or 2 or 6 or 7 => 1, 3 or 8 => 2, 4 or 9 or 11 or 13 => 4, 5 or 10 or 12 or 16 or 17 or 18 => 8, _ => 0 };

    static bool IfdFind(ReadOnlySpan<byte> t, bool le, uint ifd, ushort tag, out uint valOff, out uint count)
    {
        valOff = 0; count = 0;
        if (ifd < 8 || ifd + 2 > t.Length) return false;
        int n = R16(t, (int)ifd, le);
        if (n > 512) return false;
        for (int i = 0; i < n; i++)
        {
            long e = ifd + 2 + 12L * i;
            if (e + 12 > t.Length) return false;
            if (R16(t, (int)e, le) != tag) continue;
            int sz = ExifTypeSize(R16(t, (int)e + 2, le));
            count = R32(t, (int)e + 4, le);
            if (sz == 0) return false;
            valOff = (ulong)count * (ulong)sz <= 4 ? (uint)(e + 8) : R32(t, (int)e + 8, le);
            return true;
        }
        return false;
    }

    static DateTime? ParseExifDate(ReadOnlySpan<byte> d)
    {
        if (d.Length < 19 || d[4] != ':' || d[7] != ':' || d[13] != ':' || d[16] != ':') return null;
        static int N(ReadOnlySpan<byte> s, int o, int n)
        {
            int v = 0;
            for (int i = 0; i < n; i++) { int x = s[o + i] - '0'; if (x < 0 || x > 9) return -1; v = v * 10 + x; }
            return v;
        }
        int y = N(d, 0, 4), mo = N(d, 5, 2), da = N(d, 8, 2), hh = N(d, 11, 2), mi = N(d, 14, 2), se = N(d, 17, 2);
        if (y < 1990 || y > 2100 || mo < 1 || mo > 12 || da < 1 || da > 31 || hh < 0 || hh > 23 || mi < 0 || mi > 59 || se < 0 || se > 59) return null;
        try { return new DateTime(y, mo, da, hh, mi, se, DateTimeKind.Utc); }
        catch (ArgumentException) { return null; }
    }

    static DateTime? ExifTime(ReadOnlySpan<byte> t)
    {
        if (t.Length < 16) return null;
        bool le;
        if (t[0] == 'I' && t[1] == 'I') le = true; else if (t[0] == 'M' && t[1] == 'M') le = false; else return null;
        if (R16(t, 2, le) != 42) return null;
        uint ifd0 = R32(t, 4, le);
        if (IfdFind(t, le, ifd0, 0x8769, out uint vo, out _) && vo + 4 <= t.Length)
        {
            uint exif = R32(t, (int)vo, le);
            foreach (ushort tag in new ushort[] { 0x9003, 0x9004 })
                if (IfdFind(t, le, exif, tag, out uint dv, out uint dc) && dc >= 19 && dv + 19 <= t.Length)
                {
                    var r = ParseExifDate(t.Slice((int)dv, 19));
                    if (r != null) return r;
                }
        }
        if (IfdFind(t, le, ifd0, 0x0132, out uint mv, out uint mc) && mc >= 19 && mv + 19 <= t.Length)
            return ParseExifDate(t.Slice((int)mv, 19));
        return null;
    }

    // ================================================================ PNG
    static CarveHit? Png(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 33 || !Has(h, 0, PngSig)) return null;
        if (B32(h, 8) != 13 || !Has(h, 12, "IHDR"u8)) return null;
        uint w = B32(h, 16), ht = B32(h, 20);
        byte depth = h[24], ct = h[25];
        if (w == 0 || ht == 0 || w > 0x7FFFFFFF || ht > 0x7FFFFFFF) return null;
        if (depth is not (1 or 2 or 4 or 8 or 16) || ct is not (0 or 2 or 3 or 4 or 6) || h[26] != 0 || h[27] != 0 || h[28] > 1) return null;
        if (CarveCrc.Crc32(h.Slice(12, 17)) != B32(h, 29)) return null;
        if (!c.Enabled("png")) return null;
        long limit = Math.Min(c.Len, pos + c.MaxOf("png"));
        long off = pos + 33;
        bool idat = false;
        for (int guard = 0; guard < 2_000_000; guard++)
        {
            var s = c.W1.At(off, 12, 16384);
            if (s.Length < 12) break;
            uint len = B32(s, 0);
            if (len > 0x7FFFFFFF || !IsAlpha4(s, 4)) break;
            if (Has(s, 4, "IEND"u8))
            {
                if (len == 0 && B32(s, 8) == 0xAE426082) return c.Make(pos, "png", off + 12 - pos, true);
                break;
            }
            if (Has(s, 4, "IDAT"u8)) idat = true;
            long next = off + 12 + len;
            if (next > limit) return idat ? c.Make(pos, "png", limit - pos, false) : null;
            off = next;
        }
        return idat ? c.Make(pos, "png", off - pos, false) : null;
    }

    // ================================================================ GIF
    static CarveHit? Gif(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 14 || !(Has(h, 0, "GIF87a"u8) || Has(h, 0, "GIF89a"u8))) return null;
        if (U16(h, 6) == 0 || U16(h, 8) == 0) return null;
        int packed = h[10];
        long off = pos + 13 + ((packed & 0x80) != 0 ? 3L << ((packed & 7) + 1) : 0);
        byte first = off - pos < h.Length ? h[(int)(off - pos)] : (byte)0;
        if (off - pos < h.Length && first != 0x21 && first != 0x2C && first != 0x3B) return null;
        if (!c.Enabled("gif")) return null;
        long limit = Math.Min(c.Len, pos + c.MaxOf("gif"));
        bool img = false;
        for (int guard = 0; guard < 8_000_000 && off < limit; guard++)
        {
            var s = c.W1.At(off, 12, 65536);
            if (s.Length < 1) break;
            byte b = s[0];
            if (b == 0x3B) return img ? c.Make(pos, "gif", off + 1 - pos, true) : null;
            if (b == 0x2C)
            {
                if (s.Length < 11) break;
                int p = s[9];
                off += 10 + ((p & 0x80) != 0 ? 3L << ((p & 7) + 1) : 0);
                var m = c.W1.At(off, 1);
                if (m.Length < 1 || m[0] < 1 || m[0] > 11) return img ? c.Make(pos, "gif", off - pos, false) : null;
                off++;
                img = true;
            }
            else if (b == 0x21)
            {
                if (s.Length < 2) break;
                off += 2;
            }
            else return img ? c.Make(pos, "gif", off - pos, false) : null;
            // sub-blocks
            while (off < limit)
            {
                var n = c.W1.At(off, 1, 65536);
                if (n.Length < 1) return img ? c.Make(pos, "gif", off - pos, false) : null;
                int sz = n[0];
                off += 1 + sz;
                if (sz == 0) break;
            }
        }
        return img ? c.Make(pos, "gif", Math.Min(off, limit) - pos, false) : null;
    }

    // ================================================================ BMP
    static CarveHit? Bmp(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h[1] != 'M' || h.Length < 54) return null;
        if (U16(h, 6) != 0 || U16(h, 8) != 0) return null;
        uint size = U32(h, 2), dataOff = U32(h, 10), dib = U32(h, 14);
        if (dib is not (12 or 40 or 52 or 56 or 64 or 108 or 124)) return null;
        long w, ht; int planes, bpp; uint comp = 0;
        if (dib == 12) { w = U16(h, 18); ht = U16(h, 20); planes = U16(h, 22); bpp = U16(h, 24); }
        else { w = (int)U32(h, 18); ht = (int)U32(h, 22); planes = U16(h, 26); bpp = U16(h, 28); comp = U32(h, 30); }
        if (planes != 1 || bpp is not (1 or 4 or 8 or 16 or 24 or 32) || comp > 6) return null;
        ht = Math.Abs(ht);
        if (w < 1 || w > 1_000_000 || ht < 1 || ht > 1_000_000) return null;
        if (dataOff < 14 + dib || dataOff > size || size < 26) return null;
        if (!c.Enabled("bmp")) return null;
        long row = ((w * bpp + 31) / 32) * 4, exp = dataOff + row * ht;
        bool exact = comp is 1 or 2 or 4 or 5 || Math.Abs(exp - size) <= 3;
        return c.Make(pos, "bmp", size, exact);
    }

    // ================================================================ TIFF and TIFF based raws
    sealed class TiffInfo
    {
        public long MaxEnd = 8;
        public bool Dng, Strips, BadStrips;
        public string Make = "";
    }

    struct TiffTag { public bool Set; public int Type; public uint Count; public uint Val; public int EntryPos; }

    static CarveHit? TiffFamily(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        bool le;
        if (h[0] == 'I' && h[1] == 'I') le = true; else if (h[0] == 'M' && h[1] == 'M') le = false; else return null;
        ushort magic = R16(h, 2, le);
        string kind = "tif";
        if (le && (magic == 0x4F52 || magic == 0x5352)) kind = "orf";
        else if (le && magic == 0x0055) kind = "rw2";
        else if (magic != 42) return null;
        else if (le && h[8] == 'C' && h[9] == 'R' && h[10] == 2) kind = "cr2";
        uint ifd0 = R32(h, 4, le);
        if (ifd0 < 8 || ifd0 > 0x20000000) return null;
        long limit = Math.Min(c.Len, pos + c.MaxOf("tif"));
        var t = new TiffInfo();
        if (!TiffWalk(c, pos, le, ifd0, limit, t) || t.MaxEnd < 16) return null;
        string ext = kind;
        if (t.Dng) ext = "dng";
        else if (kind == "tif")
        {
            string mk = t.Make.ToUpperInvariant();
            if (mk.StartsWith("NIKON")) ext = "nef";
            else if (mk.StartsWith("SONY")) ext = "arw";
            else if (mk.StartsWith("PENTAX") || mk.StartsWith("RICOH")) ext = "pef";
            else if (mk.StartsWith("OLYMPUS")) ext = "orf";
            else if (mk.StartsWith("PANASONIC")) ext = "rw2";
        }
        if (!c.Enabled(ext)) return null;
        return c.Make(pos, ext, t.MaxEnd, t.Strips && !t.BadStrips);
    }

    static bool TiffWalk(Carver c, long pos, bool le, uint ifd0, long limit, TiffInfo t)
    {
        var queue = new uint[64];
        var seen = new uint[64];
        int qn = 0, sn = 0, done = 0;
        queue[qn++] = ifd0;
        bool first = true;
        while (qn > 0 && done < 64)
        {
            uint o = queue[--qn];
            bool dup = false;
            for (int i = 0; i < sn; i++) if (seen[i] == o) { dup = true; break; }
            if (dup) continue;
            seen[sn++] = o;
            done++;
            bool ok = TiffIfd(c, pos, le, o, limit, t, queue, ref qn, first);
            if (first && !ok) return false;
            first = false;
        }
        return true;
    }

    static bool TiffIfd(Carver c, long pos, bool le, uint o, long limit, TiffInfo t, uint[] queue, ref int qn, bool isFirst)
    {
        long avail = limit - pos;
        if (o < 8 || o + 2 > avail) return false;
        var s = c.W1.At(pos + o, 2, 4096);
        if (s.Length < 2) return false;
        int n = R16(s, 0, le);
        if (n == 0 || n > 4096) return false;
        int need = 2 + n * 12 + 4;
        var d = c.W1.At(pos + o, need, need);
        if (d.Length < need) return false;
        d.CopyTo(c.Tmp);
        var e = c.Tmp.AsSpan(0, need);
        t.MaxEnd = Math.Max(t.MaxEnd, o + need);
        TiffTag tOff = default, tCnt = default, tTOff = default, tTCnt = default, tJpg = default, tJpgLen = default;
        int prevTag = -1;
        for (int i = 0; i < n; i++)
        {
            int p = 2 + 12 * i;
            int tag = R16(e, p, le), type = R16(e, p + 2, le);
            uint count = R32(e, p + 4, le), val = R32(e, p + 8, le);
            int sz = ExifTypeSize(type);
            if (sz == 0 || tag <= prevTag && isFirst) return false;
            prevTag = tag;
            ulong bytes = (ulong)count * (ulong)sz;
            if (bytes > 4)
            {
                ulong end = (ulong)val + bytes;
                if (val < 8 || end > (ulong)avail)
                {
                    if (isFirst) return false;
                    continue;
                }
                if ((long)end > t.MaxEnd) t.MaxEnd = (long)end;
            }
            var r = new TiffTag { Set = true, Type = type, Count = count, Val = val, EntryPos = p };
            switch (tag)
            {
                case 273: tOff = r; break;
                case 279: tCnt = r; break;
                case 324: tTOff = r; break;
                case 325: tTCnt = r; break;
                case 513: tJpg = r; break;
                case 514: tJpgLen = r; break;
                case 50706: t.Dng = true; break;
                case 271:
                    if (isFirst && t.Make.Length == 0 && bytes > 4 && bytes < 4096)
                    {
                        var ms = c.W2.At(pos + val, (int)Math.Min(bytes, 24), 256);
                        int z = ms.IndexOf((byte)0);
                        if (z >= 0) ms = ms[..z];
                        if (IsAsciiText(ms)) t.Make = System.Text.Encoding.ASCII.GetString(ms);
                    }
                    break;
                case 330:
                    if (type == 4 && count >= 1 && count <= 16)
                    {
                        if (count == 1) { if (qn < 60) queue[qn++] = val; }
                        else
                        {
                            var sub = c.W2.At(pos + val, (int)count * 4, 256);
                            if (sub.Length >= count * 4)
                                for (int k = 0; k < count; k++) if (qn < 60) queue[qn++] = R32(sub, k * 4, le);
                        }
                    }
                    break;
                case 34665:
                case 34853:
                case 40965:
                    if (type == 4 && count == 1 && qn < 60) queue[qn++] = val;
                    break;
            }
        }
        uint next = R32(e, 2 + 12 * n, le);
        if (next != 0 && qn < 60) queue[qn++] = next;
        if (tOff.Set && tCnt.Set) TiffPair(c, pos, le, e, tOff, tCnt, avail, t);
        if (tTOff.Set && tTCnt.Set) TiffPair(c, pos, le, e, tTOff, tTCnt, avail, t);
        if (tJpg.Set && tJpgLen.Set && tJpg.Count == 1 && tJpgLen.Count == 1)
        {
            ulong end = (ulong)tJpg.Val + tJpgLen.Val;
            if (tJpg.Val >= 8 && end <= (ulong)avail && (long)end > t.MaxEnd) t.MaxEnd = (long)end;
        }
        return true;
    }

    static bool TiffChunk(Carver c, long pos, bool le, ReadOnlySpan<byte> e, in TiffTag r, uint idx, int take, ulong[] dest)
    {
        int size = ExifTypeSize(r.Type);
        if (size == 0 || size > 8) return false;
        if ((ulong)r.Count * (ulong)size <= 4)
        {
            for (int k = 0; k < take; k++)
            {
                int o = r.EntryPos + 8 + (int)(idx + k) * size;
                dest[k] = size == 1 ? e[o] : size == 2 ? R16(e, o, le) : R32(e, o, le);
            }
            return true;
        }
        return c.ReadUInts(pos + r.Val + (long)idx * size, size, take, le, dest);
    }

    static void TiffPair(Carver c, long pos, bool le, ReadOnlySpan<byte> e, in TiffTag offs, in TiffTag cnts, long avail, TiffInfo t)
    {
        if (offs.Count != cnts.Count || offs.Count == 0 || offs.Count > 4_000_000) return;
        var a = c.ArrA; var b = c.ArrB;
        for (uint idx = 0; idx < offs.Count; idx += 16384)
        {
            int take = (int)Math.Min(16384u, offs.Count - idx);
            if (!TiffChunk(c, pos, le, e, offs, idx, take, a) || !TiffChunk(c, pos, le, e, cnts, idx, take, b)) { t.BadStrips = true; return; }
            for (int k = 0; k < take; k++)
            {
                if (b[k] == 0) continue;
                ulong end = a[k] + b[k];
                if (a[k] < 8 || end > (ulong)avail) { t.BadStrips = true; continue; }
                if ((long)end > t.MaxEnd) t.MaxEnd = (long)end;
                t.Strips = true;
            }
        }
    }

    // ================================================================ Fujifilm RAF
    static CarveHit? Raf(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 0x70 || !Has(h, 0, "FUJIFILMCCD-RAW "u8)) return null;
        long end = 0;
        for (int o = 0x54; o <= 0x64; o += 8)
        {
            ulong off = B32(h, o), len = B32(h, o + 4);
            if (len != 0 && off >= 0x70) end = Math.Max(end, (long)(off + len));
        }
        if (end < 0x70) return null;
        return c.Make(pos, "raf", end, true);
    }

    // ================================================================ ICO / CUR
    static CarveHit? Ico(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h[0] != 0 || h[1] != 0 || h[3] != 0 || (h[2] != 1 && h[2] != 2)) return null;
        bool cur = h[2] == 2;
        int count = U16(h, 4);
        if (count < 1 || count > 256 || h.Length < 6 + count * 16) return null;
        long dirEnd = 6 + count * 16, end = 0;
        for (int i = 0; i < count; i++)
        {
            int e = 6 + i * 16;
            if (h[e + 3] != 0) return null;
            ushort bpp = U16(h, e + 6);
            if (!cur && bpp > 32) return null;
            uint size = U32(h, e + 8), off = U32(h, e + 12);
            if (size < 16 || size > 4 * MiB || off < dirEnd || off > 4 * MiB) return null;
            end = Math.Max(end, (long)off + size);
        }
        uint off0 = U32(h, 18);
        var img = c.W1.At(pos + off0, 8, 4096);
        if (img.Length < 8 || !(Has(img, 0, "\x28\0\0\0"u8) || Has(img, 0, PngSig[..4]))) return null;
        return c.Make(pos, cur ? "cur" : "ico", end, true);
    }

    // ================================================================ PSD / PSB
    static CarveHit? Psd(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 30 || !Has(h, 0, "8BPS"u8)) return null;
        int ver = B16(h, 4);
        if (ver != 1 && ver != 2) return null;
        for (int i = 6; i < 12; i++) if (h[i] != 0) return null;
        int ch = B16(h, 12), depth = B16(h, 22), mode = B16(h, 24);
        uint ht = B32(h, 14), w = B32(h, 18);
        long maxDim = ver == 1 ? 30000 : 300000;
        if (ch < 1 || ch > 56 || ht < 1 || w < 1 || ht > maxDim || w > maxDim || depth is not (1 or 8 or 16 or 32) || mode > 9) return null;
        string ext = ver == 1 ? "psd" : "psb";
        if (!c.Enabled(ext)) return null;
        long off = pos + 26;
        for (int sec = 0; sec < 3; sec++)
        {
            bool big = sec == 2 && ver == 2;
            var s = c.W1.At(off, 8, 4096);
            if (s.Length < (big ? 8 : 4)) return null;
            ulong len = big ? B64(s, 0) : B32(s, 0);
            if (len > (ulong)c.Len) return null;
            off += (big ? 8 : 4) + (long)len;
        }
        var cs = c.W1.At(off, 2, 4096);
        if (cs.Length < 2) return null;
        int comp = B16(cs, 0);
        off += 2;
        long rowBytes = ((long)w * depth + 7) / 8;
        if (comp == 0) return c.Make(pos, ext, off - pos + rowBytes * ht * ch, true);
        if (comp == 1)
        {
            long entries = (long)ht * ch;
            int es = ver == 1 ? 2 : 4;
            if (entries > 8_000_000) return c.Make(pos, ext, off - pos + rowBytes * ht * ch, false);
            long total = 0, tp = off, left = entries;
            while (left > 0)
            {
                int take = (int)Math.Min(left, Carver.BigSize / es);
                var blk = c.Block(tp, take * es);
                if (blk.Length < take * es) return c.Make(pos, ext, c.Len - pos, false);
                for (int i = 0; i < take; i++) total += es == 2 ? B16(blk, i * 2) : B32(blk, i * 4);
                tp += take * es; left -= take;
            }
            return c.Make(pos, ext, off - pos + entries * es + total, true);
        }
        return c.Make(pos, ext, off - pos + rowBytes * ht * ch, false);
    }

    // ================================================================ JPEG 2000
    static readonly string[] Jp2Boxes = { "jP  ", "ftyp", "rreq", "jp2h", "jp2c", "jp2i", "xml ", "uuid", "uinf", "jpch", "jplh" };

    static CarveHit? Jp2(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 32 || !Has(h, 0, Jp2Sig) || !Has(h, 16, "ftyp"u8)) return null;
        if (!c.Enabled("jp2")) return null;
        long limit = Math.Min(c.Len, pos + c.MaxOf("jp2"));
        long off = pos + 12;
        bool code = false, open = false;
        for (int guard = 0; guard < 4096 && off < limit; guard++)
        {
            var s = c.W1.At(off, 16, 16384);
            if (s.Length < 8) break;
            ulong len = B32(s, 0);
            int hdr = 8;
            if (len == 1) { if (s.Length < 16) break; len = B64(s, 8); hdr = 16; }
            if (!IsPrintable4(s, 4)) break;
            string t = System.Text.Encoding.ASCII.GetString(s.Slice(4, 4));
            if (Array.IndexOf(Jp2Boxes, t) < 0) break;
            if (len == 0) { if (t != "jp2c") break; open = true; off = limit; code = true; break; }
            if (len < (ulong)hdr || len > (ulong)(limit - off)) { if (len > (ulong)(limit - off) && t == "jp2c") { code = true; off = limit; open = true; } break; }
            if (t == "jp2c") code = true;
            off += (long)len;
        }
        if (!code) return null;
        return c.Make(pos, "jp2", off - pos, !open);
    }

    // ================================================================ GIMP XCF
    static CarveHit? Xcf(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 20 || !Has(h, 0, "gimp xcf "u8)) return null;
        bool ok = (Has(h, 9, "file\0"u8)) || (h[9] == 'v' && h[10] >= '0' && h[10] <= '9' && h[11] >= '0' && h[11] <= '9' && h[12] >= '0' && h[12] <= '9' && h[13] == 0);
        if (!ok) return null;
        int o = h[9] == 'v' ? 14 : 14;
        if (h.Length < o + 8) return null;
        uint w = B32(h, o), ht = B32(h, o + 4);
        if (w == 0 || ht == 0 || w > 262144 || ht > 262144) return null;
        // size is not stored in the header: sensible maximum, the engine trims it
        return c.Make(pos, "xcf", Math.Min(c.MaxOf("xcf"), 64 * MiB), false);
    }

    // ================================================================ WMF / EMF
    static CarveHit? Wmf(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 40 || !Has(h, 0, WmfMagic)) return null;
        ushort x = 0;
        for (int i = 0; i < 20; i += 2) x ^= U16(h, i);
        if (x != U16(h, 20) || U32(h, 16) != 0) return null;
        ushort type = U16(h, 22), hs = U16(h, 24), ver = U16(h, 26);
        if ((type != 1 && type != 2) || hs != 9 || (ver != 0x0100 && ver != 0x0300)) return null;
        uint words = U32(h, 28);
        if (words < 9) return null;
        return c.Make(pos, "wmf", 22 + (long)words * 2, true);
    }

    static CarveHit? Emf(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 88 || U32(h, 0) != 1 || U32(h, 40) != 0x464D4520 || U32(h, 44) != 0x10000) return null;
        uint hsz = U32(h, 4), bytes = U32(h, 48);
        if (hsz < 88 || hsz > 65536 || (hsz & 3) != 0 || bytes < hsz || (bytes & 3) != 0) return null;
        uint recs = U32(h, 52);
        if (recs == 0) return null;
        return c.Make(pos, "emf", bytes, true);
    }
}
