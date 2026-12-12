// M4 carving: documents (pdf, postscript, OLE2 office files, zip family, rtf, djvu, chm, mobi).
using System.Buffers;
using System.Text;
using static OpenSalvage.Core.Carving.CarveU;

namespace OpenSalvage.Core.Carving;

internal static partial class CarveSignatures
{
    internal static void RegisterDocuments(CarveReg r)
    {
        const FileCategory D = FileCategory.Document;
        r.T("pdf", "PDF document", D, 1 * GiB);
        r.T("ps", "PostScript document", D, 64 * MiB);
        r.T("doc", "Word document (97-2003)", D, 2 * GiB);
        r.T("xls", "Excel workbook (97-2003)", D, 2 * GiB);
        r.T("ppt", "PowerPoint presentation (97-2003)", D, 2 * GiB);
        r.T("msg", "Outlook message", FileCategory.Email, 2 * GiB);
        r.T("msi", "Windows Installer package", FileCategory.Executable, 2 * GiB);
        r.T("vsd", "Visio drawing", D, 2 * GiB);
        r.T("pub", "Publisher document", D, 2 * GiB);
        r.T("ole", "OLE2 compound file", FileCategory.Other, 2 * GiB);
        r.T("docx", "Word document", D, 8 * GiB);
        r.T("xlsx", "Excel workbook", D, 8 * GiB);
        r.T("pptx", "PowerPoint presentation", D, 8 * GiB);
        r.T("odt", "OpenDocument text", D, 8 * GiB);
        r.T("ods", "OpenDocument spreadsheet", D, 8 * GiB);
        r.T("odp", "OpenDocument presentation", D, 8 * GiB);
        r.T("epub", "EPUB e-book", D, 8 * GiB);
        r.T("xps", "XPS document", D, 8 * GiB);
        r.T("jar", "Java archive", FileCategory.Executable, 8 * GiB);
        r.T("apk", "Android package", FileCategory.Executable, 8 * GiB);
        r.T("zip", "ZIP archive", FileCategory.Archive, 8 * GiB);
        r.T("rtf", "Rich Text document", D, 256 * MiB);
        r.T("djvu", "DjVu document", D, 1 * GiB);
        r.T("chm", "Compiled HTML help", D, 1 * GiB);
        r.T("mobi", "Mobipocket e-book", D, 256 * MiB);

        r.S("pdf ps eps", PdfOrPs, '%');
        r.S("eps", DosEps, 0xC5);
        r.S("doc xls ppt msg msi vsd pub ole", Ole2, 0xD0);
        r.S("docx xlsx pptx odt ods odp epub xps jar apk zip", Zip, 'P');
        r.S("rtf", Rtf, '{');
        r.S("djvu", Djvu, 'A');
        r.S("chm", Chm, 'I');
        r.G(CarveGate.Mobi60, "mobi", Mobi);
    }

    // ================================================================ PDF / PostScript
    static bool PdfContinues(ReadOnlySpan<byte> s)
    {
        int i = 0;
        while (i < s.Length && (s[i] == '\r' || s[i] == '\n' || s[i] == ' ' || s[i] == '\t')) i++;
        var t = s[i..];
        if (t.Length < 4) return false;
        if (Has(t, 0, "%PDF"u8)) return false;
        if (t[0] == '%') return true;
        if (Has(t, 0, "xref"u8) || Has(t, 0, "trailer"u8) || Has(t, 0, "startxref"u8) || Has(t, 0, "<<"u8)) return true;
        int p = 0, d1 = 0;
        while (p < t.Length && t[p] >= '0' && t[p] <= '9') { p++; d1++; }
        if (d1 == 0 || d1 > 10 || p >= t.Length || t[p] != ' ') return false;
        p++;
        int d2 = 0;
        while (p < t.Length && t[p] >= '0' && t[p] <= '9') { p++; d2++; }
        if (d2 == 0 || d2 > 5 || p + 4 > t.Length || t[p] != ' ') return false;
        return Has(t, p + 1, "obj"u8);
    }

    static CarveHit? PdfOrPs(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 16) return null;
        if (Has(h, 0, "%PDF-"u8))
        {
            if (!((h[5] == '1' && h[6] == '.') || (h[5] == '2' && h[6] == '.')) || h[7] < '0' || h[7] > '9' || !c.Enabled("pdf")) return null;
            long limit = Math.Min(c.Len, pos + c.MaxOf("pdf"));
            long off = pos + 8, lastEof = -1;
            bool nextHeader = false;
            for (int guard = 0; guard < 10000; guard++)
            {
                long q = c.IndexOf(off, limit, "%%EOF"u8);
                if (q < 0) break;
                var s = c.W1.At(q + 5, 96, 4096);
                int e = 0;
                if (s.Length > 0 && s[0] == '\r') e = s.Length > 1 && s[1] == '\n' ? 2 : 1;
                else if (s.Length > 0 && s[0] == '\n') e = 1;
                lastEof = q + 5 + e;
                if (s.Length == 0 || !PdfContinues(s)) { nextHeader = true; break; }
                off = lastEof;
            }
            if (lastEof < 0) return c.Make(pos, "pdf", limit - pos, false);
            return c.Make(pos, "pdf", lastEof - pos, nextHeader || lastEof >= limit);
        }
        if (Has(h, 0, "%!PS-Adobe-"u8))
        {
            int nl = h.IndexOf((byte)'\n');
            if (nl < 0) nl = Math.Min(h.Length, 128);
            bool epsf = h[..Math.Min(nl, h.Length)].IndexOf("EPSF"u8) >= 0;
            string ext = epsf ? "eps" : "ps";
            if (!c.Enabled(ext)) return null;
            long end = c.MarkerEnd(pos, "%%EOF"u8, c.MaxOf(ext), false, false);
            if (end < 0) return null;
            var s = c.W1.At(end, 2, 4096);
            if (s.Length > 0 && s[0] == '\r') end += s.Length > 1 && s[1] == '\n' ? 2 : 1;
            else if (s.Length > 0 && s[0] == '\n') end++;
            return c.Make(pos, ext, end - pos, true);
        }
        return null;
    }

    static CarveHit? DosEps(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 32 || !Has(h, 0, DosEpsMagic) || U32(h, 4) != 30) return null;
        long end = 0;
        for (int o = 4; o <= 20; o += 8)
        {
            ulong off = U32(h, o), len = U32(h, o + 4);
            if (len != 0 && off >= 30) end = Math.Max(end, (long)(off + len));
        }
        return end > 30 ? c.Make(pos, "eps", end, true) : null;
    }

    // ================================================================ OLE2 compound files
    static readonly byte[] OleSig = { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 };
    static readonly byte[] OleMsiClsid = { 0x84, 0x10, 0x0C, 0x00, 0, 0, 0, 0, 0xC0, 0, 0, 0, 0, 0, 0, 0x46 };
    static readonly byte[] OleMsgClsid = { 0x0B, 0x0D, 0x02, 0x00, 0, 0, 0, 0, 0xC0, 0, 0, 0, 0, 0, 0, 0x46 };

    static CarveHit? Ole2(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 512 || !Has(h, 0, OleSig)) return null;
        int major = U16(h, 26), sh = U16(h, 30), msh = U16(h, 32);
        if (U16(h, 28) != 0xFFFE || msh != 6 || !((major == 3 && sh == 9) || (major == 4 && sh == 12))) return null;
        int ss = 1 << sh, perFat = ss / 4;
        uint numFat = U32(h, 44), firstDir = U32(h, 48), firstDifat = U32(h, 68), numDifat = U32(h, 72);
        if (numFat == 0 || numFat > 40000 || numDifat > 4096 || U32(h, 56) != 4096) return null;
        long avail = c.Len - pos;
        var fats = new uint[numFat];
        int nf = 0;
        for (int i = 0; i < 109 && nf < numFat; i++)
        {
            uint v = U32(h, 76 + 4 * i);
            if (v >= 0xFFFFFFFA) break;
            fats[nf++] = v;
        }
        uint d = firstDifat;
        for (uint k = 0; k < numDifat && nf < numFat && d < 0xFFFFFFFA; k++)
        {
            var sec = c.W1.At(pos + (d + 1L) * ss, ss, ss);
            if (sec.Length < ss) return null;
            int per = perFat - 1;
            for (int j = 0; j < per && nf < numFat; j++)
            {
                uint v = U32(sec, j * 4);
                if (v >= 0xFFFFFFFA) break;
                fats[nf++] = v;
            }
            d = U32(sec, per * 4);
        }
        if (nf == 0) return null;
        for (int i = 0; i < nf; i++) if ((fats[i] + 2L) * ss > avail) return null;

        // highest used sector = last non-FREESECT FAT entry
        long highest = -1;
        for (int i = nf - 1; i >= 0 && highest < 0; i--)
        {
            var f = c.W1.At(pos + (fats[i] + 1L) * ss, ss, ss);
            if (f.Length < ss) return null;
            for (int j = perFat - 1; j >= 0; j--)
                if (U32(f, j * 4) != 0xFFFFFFFF) { highest = (long)i * perFat + j; break; }
        }
        if (highest < 1) return null;

        // directory entries decide the subtype
        bool word = false, wb = false, ppt = false, msg = false, vsd = false, pub = false, msi = false;
        uint sct = firstDir;
        for (int n = 0; n < 64 && sct < 0xFFFFFFFA; n++)
        {
            var dsec = c.W1.At(pos + (sct + 1L) * ss, ss, ss);
            if (dsec.Length < ss) break;
            for (int e = 0; e + 128 <= ss; e += 128)
            {
                int nlen = U16(dsec, e + 64), type = dsec[e + 66];
                if (type == 0 || nlen < 2 || nlen > 64) continue;
                string name = Encoding.Unicode.GetString(dsec.Slice(e, nlen - 2));
                if (type == 5)
                {
                    if (Has(dsec, e + 80, OleMsiClsid)) msi = true;
                    else if (Has(dsec, e + 80, OleMsgClsid)) msg = true;
                    continue;
                }
                if (name == "WordDocument") word = true;
                else if (name == "Workbook" || name == "Book") wb = true;
                else if (name == "PowerPoint Document") ppt = true;
                else if (name.StartsWith("__substg1.0_") || name == "__properties_version1.0") msg = true;
                else if (name == "VisioDocument") vsd = true;
                else if (name == "Quill") pub = true;
                else if (name.Length > 0 && name[0] == '䡀') msi = true;
            }
            uint fi = sct / (uint)perFat;
            if (fi >= nf) break;
            var fsec = c.W1.At(pos + (fats[fi] + 1L) * ss, ss, ss);
            if (fsec.Length < ss) break;
            sct = U32(fsec, (int)(sct % (uint)perFat) * 4);
        }
        string ext = msi ? "msi" : word ? "doc" : wb ? "xls" : ppt ? "ppt" : msg ? "msg" : vsd ? "vsd" : pub ? "pub" : "ole";
        if (!c.Enabled(ext)) return null;
        return c.Make(pos, ext, (highest + 2) * ss, true);
    }

    // ================================================================ ZIP family
    sealed class ZipNames
    {
        public bool Content, Word, Xl, Ppt, Manifest, Android, Fdseq, Dex;
        public string? Mime;
        public int Count;
    }

    static void ZipAddName(ZipNames z, ReadOnlySpan<byte> n)
    {
        z.Count++;
        if (n.StartsWith("word/"u8)) z.Word = true;
        else if (n.StartsWith("xl/"u8)) z.Xl = true;
        else if (n.StartsWith("ppt/"u8)) z.Ppt = true;
        else if (n.SequenceEqual("[Content_Types].xml"u8)) z.Content = true;
        else if (n.SequenceEqual("META-INF/MANIFEST.MF"u8)) z.Manifest = true;
        else if (n.SequenceEqual("AndroidManifest.xml"u8)) z.Android = true;
        else if (n.SequenceEqual("classes.dex"u8)) z.Dex = true;
        else if (n.EndsWith(".fdseq"u8)) z.Fdseq = true;
    }

    static string ZipExt(ZipNames z)
    {
        if (z.Android && (z.Dex || z.Manifest || z.Count > 0)) return "apk";
        if (z.Mime != null)
        {
            if (z.Mime == "application/epub+zip") return "epub";
            if (z.Mime == "application/vnd.oasis.opendocument.text") return "odt";
            if (z.Mime == "application/vnd.oasis.opendocument.spreadsheet") return "ods";
            if (z.Mime == "application/vnd.oasis.opendocument.presentation") return "odp";
        }
        if (z.Fdseq) return "xps";
        if (z.Content)
        {
            if (z.Word) return "docx";
            if (z.Xl) return "xlsx";
            if (z.Ppt) return "pptx";
        }
        if (z.Manifest) return "jar";
        return "zip";
    }

    static bool ZipLocalValid(ReadOnlySpan<byte> s)
    {
        if (s.Length < 30 || s[0] != 'P' || s[1] != 'K' || s[2] != 3 || s[3] != 4) return false;
        if (U16(s, 4) > 100 || (U16(s, 6) & ~0x387F) != 0) return false;
        switch (U16(s, 8))
        {
            case 0: case 1: case 2: case 3: case 4: case 5: case 6: case 8: case 9: case 10: case 12: case 14: case 18: case 19: case 20:
            case 93: case 94: case 95: case 96: case 97: case 98: case 99: break;
            default: return false;
        }
        int nl = U16(s, 26), el = U16(s, 28);
        if (nl < 1 || nl > 1024 || el > 16384) return false;
        ushort date = U16(s, 12);
        if (date != 0 && (((date >> 5) & 15) is < 1 or > 12 || (date & 31) is < 1 or > 31)) return false;
        int chk = Math.Min(Math.Min(nl, s.Length - 30), 64);
        for (int i = 0; i < chk; i++) if (s[30 + i] < 0x20 || s[30 + i] == 0x7F) return false;
        return true;
    }

    static bool IsPkSig(ReadOnlySpan<byte> s, int o) =>
        s.Length >= o + 4 && s[o] == 'P' && s[o + 1] == 'K' &&
        ((s[o + 2] == 3 && s[o + 3] == 4) || (s[o + 2] == 1 && s[o + 3] == 2) || (s[o + 2] == 5 && s[o + 3] == 6) || (s[o + 2] == 6 && s[o + 3] == 6));

    static long ZipCheckDd(Carver c, long q, long dataStart)
    {
        var v = c.W2.At(q, 28, 4096);
        if (v.Length >= 24 && v[2] == 7 && v[3] == 8)
        {
            if (U32(v, 8) == (uint)(q - dataStart) && IsPkSig(v, 16)) return q + 16;
            if (U64(v, 8) == (ulong)(q - dataStart) && IsPkSig(v, 24)) return q + 24;
            return -1;
        }
        if (q - 12 >= dataStart)
        {
            var b = c.W2.At(q - 12, 12, 4096);
            if (b.Length >= 12 && U32(b, 4) == (uint)(q - 12 - dataStart)) return q;
        }
        return -1;
    }

    /// <summary>Finds the end of a streamed entry (data descriptor flag, sizes unknown): the first "PK\7\8" whose compressed size
    /// equals the distance from the data start, or a following header preceded by a signature-less descriptor.</summary>
    static long ZipFindDd(Carver c, long dataStart, long limit)
    {
        long p = dataStart;
        while (p + 16 <= limit)
        {
            int want = (int)Math.Min(Carver.BigSize, limit - p);
            var blk = c.Block(p, want);
            if (blk.Length < 16) return -1;
            int i = 0;
            while (i + 4 <= blk.Length)
            {
                int k = blk[i..].IndexOf((byte)'P');
                if (k < 0) break;
                i += k;
                if (i + 4 > blk.Length) break;
                if (blk[i + 1] == 'K')
                {
                    byte b2 = blk[i + 2], b3 = blk[i + 3];
                    if ((b2 == 7 && b3 == 8) || (b2 == 3 && b3 == 4) || (b2 == 1 && b3 == 2))
                    {
                        long r = ZipCheckDd(c, p + i, dataStart);
                        if (r >= 0) return r;
                    }
                }
                i++;
            }
            if (blk.Length < want) return -1;
            p += blk.Length - 3;
        }
        return -1;
    }

    static CarveHit? Zip(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 64 || !ZipLocalValid(h)) return null;
        long limit = Math.Min(c.Len, pos + c.MaxOf("zip"));
        var z = new ZipNames();
        long off = pos;
        int entries = 0;
        bool sawCd = false, eocd = false, trunc = false;
        // ---- local entries
        for (int guard = 0; guard < 4_000_000 && off < limit; guard++)
        {
            var s = c.W1.At(off, 30 + 300, 16384);
            if (s.Length < 30) break;
            if (U32(s, 0) != 0x04034B50) break;
            if (!ZipLocalValid(s)) break;
            int fl = U16(s, 6), method = U16(s, 8), nl = U16(s, 26), el = U16(s, 28);
            ulong csz = U32(s, 18), usz = U32(s, 22);
            long hdrEnd = off + 30 + nl + el;
            if (hdrEnd > limit) { trunc = true; break; }
            var nm = s.Slice(30, Math.Min(nl, s.Length - 30));
            bool isMime = entries == 0 && nm.SequenceEqual("mimetype"u8);
            if (entries < 20000) ZipAddName(z, nm);
            bool z64 = false;
            if ((csz == 0xFFFFFFFF || usz == 0xFFFFFFFF) && el >= 4)
            {
                var ex = c.W1.At(off + 30 + nl, Math.Min(el, 1024), 4096);
                int p = 0;
                while (p + 4 <= ex.Length)
                {
                    int id = U16(ex, p), len = U16(ex, p + 2);
                    if (id == 1)
                    {
                        int q = p + 4;
                        if (usz == 0xFFFFFFFF && q + 8 <= ex.Length) { usz = U64(ex, q); q += 8; }
                        if (csz == 0xFFFFFFFF && q + 8 <= ex.Length) csz = U64(ex, q);
                        z64 = true;
                        break;
                    }
                    p += 4 + len;
                }
            }
            if (isMime && method == 0 && csz > 0 && csz < 128)
            {
                var mt = c.W1.At(hdrEnd, (int)csz, 4096);
                if (mt.Length == (int)csz && IsAsciiText(mt)) z.Mime = Encoding.ASCII.GetString(mt);
            }
            long dataEnd;
            bool dd = (fl & 8) != 0;
            if (dd && csz == 0)
            {
                long r = ZipFindDd(c, hdrEnd, limit);
                if (r < 0) { trunc = true; off = limit; break; }
                dataEnd = r;
            }
            else
            {
                if (csz > (ulong)(limit - hdrEnd)) { trunc = true; off = limit; break; }
                dataEnd = hdrEnd + (long)csz;
                if (dd)
                {
                    var t = c.W1.At(dataEnd, 8, 4096);
                    if (t.Length >= 4 && t[0] == 'P' && t[1] == 'K' && t[2] == 7 && t[3] == 8) dataEnd += z64 ? 24 : 16;
                    else if (t.Length >= 4 && !(t[0] == 'P' && t[1] == 'K')) dataEnd += z64 ? 20 : 12;
                }
            }
            if (dataEnd > limit) { trunc = true; off = limit; break; }
            off = dataEnd;
            entries++;
        }
        if (entries == 0) return null;
        // ---- central directory
        if (!trunc)
        {
            for (int guard = 0; guard < 4_000_000 && off < limit; guard++)
            {
                var s = c.W1.At(off, 46 + 300, 65536);
                if (s.Length < 46 || U32(s, 0) != 0x02014B50) break;
                int nl = U16(s, 28), el = U16(s, 30), cl = U16(s, 32);
                if (z.Count < 70000) ZipAddName(z, s.Slice(46, Math.Min(nl, s.Length - 46)));
                sawCd = true;
                off += 46 + nl + el + cl;
            }
            for (int i = 0; i < 6 && sawCd && off < c.Len; i++)
            {
                var s = c.W1.At(off, 24, 4096);
                if (s.Length < 6) break;
                uint sig = U32(s, 0);
                if (sig == 0x06054B50)
                {
                    if (s.Length < 22) break;
                    off += 22 + U16(s, 20);
                    eocd = true;
                    break;
                }
                if (sig == 0x06064B50 && s.Length >= 12) { ulong rs = U64(s, 4); if (rs > MiB) break; off += 12 + (long)rs; }
                else if (sig == 0x07064B50) off += 20;
                else if (sig == 0x05054B50) off += 6 + U16(s, 4);
                else break;
            }
        }
        string ext = ZipExt(z);
        if (!c.Enabled(ext)) return null;
        return c.Make(pos, ext, Math.Min(off, c.Len) - pos, eocd && off <= c.Len && !trunc);
    }

    // ================================================================ RTF
    static readonly SearchValues<byte> RtfSpecial = SearchValues.Create(new byte[] { (byte)'\\', (byte)'{', (byte)'}', 0 });

    static long RtfEol(Carver c, long end)
    {
        var t = c.W1.At(end, 2, 4096);
        if (t.Length > 0 && t[0] == (byte)13) return end + (t.Length > 1 && t[1] == (byte)10 ? 2 : 1);
        return t.Length > 0 && t[0] == (byte)10 ? end + 1 : end;
    }

    static CarveHit? Rtf(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 16 || !Has(h, 0, "{\\rtf"u8) || h[5] < '0' || h[5] > '9' || !c.Enabled("rtf")) return null;
        long limit = Math.Min(c.Len, pos + c.MaxOf("rtf"));
        long p = pos;
        int depth = 0;
        bool esc = false;
        while (p < limit)
        {
            int want = (int)Math.Min(Carver.BigSize, limit - p);
            var blk = c.Block(p, want);
            if (blk.Length == 0) break;
            int i = 0;
            if (esc) { i = 1; esc = false; }
            while (i < blk.Length)
            {
                int k = blk[i..].IndexOfAny(RtfSpecial);
                if (k < 0) break;
                i += k;
                byte b = blk[i];
                if (b == 0) return c.Make(pos, "rtf", p + i - pos, false);
                if (b == '\\') { if (i + 1 >= blk.Length) { esc = true; i++; break; } i += 2; continue; }
                if (b == '{') depth++;
                else if (--depth == 0) return c.Make(pos, "rtf", RtfEol(c, p + i + 1) - pos, true);
                i++;
            }
            p += blk.Length;
            if (blk.Length < want) break;
        }
        return c.Make(pos, "rtf", Math.Min(p, limit) - pos, false);
    }

    // ================================================================ DjVu / CHM / MOBI
    static CarveHit? Djvu(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 32 || !Has(h, 0, "AT&TFORM"u8)) return null;
        if (!(Has(h, 12, "DJVM"u8) || Has(h, 12, "DJVU"u8) || Has(h, 12, "DJVI"u8) || Has(h, 12, "THUM"u8))) return null;
        uint len = B32(h, 8);
        if (len < 16) return null;
        return c.Make(pos, "djvu", 12L + len, true);
    }

    static CarveHit? Chm(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 96 || !Has(h, 0, "ITSF"u8)) return null;
        uint ver = U32(h, 4), hl = U32(h, 8);
        if ((ver != 2 && ver != 3) || hl < 0x58 || hl > 0x100 || !c.Enabled("chm")) return null;
        ulong sec0 = U64(h, 56), len0 = U64(h, 64);
        if (len0 != 0x18 || sec0 < hl || sec0 > 4096) return null;
        var s = c.W1.At(pos + (long)sec0, 24, 4096);
        if (s.Length < 24 || U32(s, 0) != 0x1FE) return null;
        ulong size = U64(s, 8);
        if (size < sec0 + 0x18 || size > (ulong)c.MaxOf("chm")) return null;
        return c.Make(pos, "chm", (long)size, true);
    }

    static CarveHit? Mobi(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 90 || !Has(h, 60, "BOOKMOBI"u8)) return null;
        int nrec = B16(h, 76);
        if (nrec < 2) return null;
        bool nulSeen = false;
        for (int i = 0; i < 32; i++)
        {
            byte b = h[i];
            if (b == 0) nulSeen = true;
            else if (nulSeen || b < 0x20 || b > 0x7E) return null;
        }
        var t = c.W1.At(pos + 78, nrec * 8, nrec * 8);
        if (t.Length < nrec * 8) return null;
        long prev = 0, max = 0;
        for (int i = 0; i < nrec; i++)
        {
            long o = B32(t, i * 8);
            if (o < prev || o < 78 + 8L * nrec) return null;
            prev = o;
            max = o;
        }
        if (pos + max + 4 > c.Len) return null;
        var l = c.W1.At(pos + max, 4, 4096);
        bool eof = l.Length >= 4 && Has(l, 0, MobiEof);
        return c.Make(pos, "mobi", max + 4, eof);
    }
}
