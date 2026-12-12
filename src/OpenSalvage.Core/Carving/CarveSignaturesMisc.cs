// M4 carving: e-mail, databases, executables, fonts and assorted other formats, plus text based types.
using System.Text;
using static OpenSalvage.Core.Carving.CarveU;

namespace OpenSalvage.Core.Carving;

internal static partial class CarveSignatures
{
    internal static void RegisterMisc(CarveReg r)
    {
        const FileCategory O = FileCategory.Other;
        r.T("pst", "Outlook data file (PST)", FileCategory.Email, 64 * GiB);
        r.T("ost", "Outlook offline data file (OST)", FileCategory.Email, 64 * GiB);
        r.T("eml", "E-mail message", FileCategory.Email, 256 * MiB);
        r.T("sqlite", "SQLite database", FileCategory.Database, 16 * GiB);
        r.T("mdb", "Access database (MDB)", FileCategory.Database, 2 * GiB);
        r.T("accdb", "Access database (ACCDB)", FileCategory.Database, 2 * GiB);
        r.T("kdbx", "KeePass database", FileCategory.Database, 64 * MiB);
        r.T("exe", "Windows executable", FileCategory.Executable, 2 * GiB);
        r.T("dll", "Windows library (DLL)", FileCategory.Executable, 2 * GiB);
        r.T("sys", "Windows driver (SYS)", FileCategory.Executable, 2 * GiB);
        r.T("elf", "ELF executable/library", FileCategory.Executable, 2 * GiB);
        r.T("class", "Java class file", FileCategory.Executable, 16 * MiB);
        r.T("ttf", "TrueType font", O, 128 * MiB);
        r.T("otf", "OpenType font", O, 128 * MiB);
        r.T("woff", "Web font (WOFF)", O, 64 * MiB);
        r.T("woff2", "Web font (WOFF2)", O, 64 * MiB);
        r.T("torrent", "BitTorrent file", O, 16 * MiB);
        r.T("lnk", "Windows shortcut", O, 1 * MiB);
        r.T("regf", "Windows registry hive", O, 1 * GiB);
        r.T("evtx", "Windows event log", O, 1 * GiB);
        r.T("blend", "Blender scene", O, 4 * GiB);
        r.T("dwg", "AutoCAD drawing", O, 256 * MiB);
        r.T("vmdk", "VMware disk (sparse)", FileCategory.Archive, 64 * GiB);
        r.T("html", "HTML page", FileCategory.Text, 64 * MiB);
        r.T("xml", "XML document", FileCategory.Text, 64 * MiB);

        r.S("pst ost", Pst, '!');
        r.S("eml", Eml, 'R', 'F', 'M');
        r.S("sqlite", Sqlite, 'S');
        r.S("mdb accdb", Mdb, 0x00);
        r.S("kdbx", Kdbx, 0x03);
        r.S("exe dll sys", Pe, 'M');
        r.S("elf", Elf, 0x7F);
        r.S("class", JavaClass, 0xCA);
        r.S("ttf otf", Sfnt, 0x00, 'O', 't');
        r.S("woff woff2", Woff, 'w');
        r.S("torrent", Torrent, 'd');
        r.S("lnk", Lnk, 'L');
        r.S("regf", Regf, 'r');
        r.S("evtx", Evtx, 'E');
        r.S("blend", Blend, 'B');
        r.S("dwg", Dwg, 'A');
        r.S("vmdk", Vmdk, 'K');
        r.S("svg html xml", Markup, '<');
    }

    // ================================================================ PST / OST
    static CarveHit? Pst(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 0x200 || !Has(h, 0, "!BDN"u8) || h[8] != 'S' || (h[9] != 'M' && h[9] != 'O')) return null;
        int ver = U16(h, 10);
        ulong size;
        if (ver == 14 || ver == 15) size = U32(h, 0xA8);
        else if (ver >= 23 && ver <= 37) size = U64(h, 0xB8);
        else return null;
        if (size < 0x4400 || size > (ulong)c.MaxOf("pst")) return null;
        return c.Make(pos, h[9] == 'O' ? "ost" : "pst", (long)size, true);
    }

    // ================================================================ e-mail (text)
    static readonly HashSet<string> EmlKnown = new(StringComparer.OrdinalIgnoreCase)
    {
        "received", "return-path", "from", "to", "subject", "date", "message-id", "mime-version", "content-type", "delivered-to",
        "reply-to", "cc", "bcc", "sender", "content-transfer-encoding", "in-reply-to", "references", "user-agent", "x-mailer",
    };

    static bool TextHeadOk(ReadOnlySpan<byte> h, int n)
    {
        n = Math.Min(n, h.Length);
        for (int i = 0; i < n; i++)
        {
            byte b = h[i];
            if (b == 0 || (b < 9) || (b > 13 && b < 32 && b != 27)) return false;
        }
        return true;
    }

    static CarveHit? Eml(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 128 || !(StartsWithIC(h, "received:"u8) || StartsWithIC(h, "return-path:"u8) || StartsWithIC(h, "from:"u8) ||
                                 StartsWithIC(h, "message-id:"u8) || StartsWithIC(h, "mime-version:"u8))) return null;
        if (pos < c.StreamEnd || !TextHeadOk(h, 512) || !c.Enabled("eml")) return null;
        int n = Math.Min(h.Length, 2048), p = 0, known = 0, lines = 0;
        while (p < n && lines < 60)
        {
            int e = h[p..n].IndexOf((byte)'\n');
            int lineEnd = e < 0 ? n : p + e;
            var line = h[p..lineEnd];
            if (line.Length > 0 && line[^1] == '\r') line = line[..^1];
            if (line.Length == 0) break;
            p = lineEnd + 1;
            if (line[0] == ' ' || line[0] == '\t') continue;
            int colon = line.IndexOf((byte)':');
            if (colon < 1 || colon > 40) break;
            var name = line[..colon];
            bool ok = true;
            foreach (byte b in name) if (!((b >= 'A' && b <= 'Z') || (b >= 'a' && b <= 'z') || (b >= '0' && b <= '9') || b == '-' || b == '_')) { ok = false; break; }
            if (!ok) return null;
            string nm = Encoding.ASCII.GetString(name);
            if (EmlKnown.Contains(nm) || nm.StartsWith("X-", StringComparison.OrdinalIgnoreCase)) known++;
            lines++;
        }
        if (known < 3) return null;
        long end = c.TextEnd(pos, c.MaxOf("eml"));
        return end - pos >= 128 ? c.MakeStream(pos, "eml", end - pos, false) : null;
    }

    // ================================================================ SQLite / Access / KeePass
    static CarveHit? Sqlite(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 100 || !Has(h, 0, "SQLite format 3\0"u8)) return null;
        int ps = B16(h, 16);
        if (ps == 1) ps = 65536;
        if (ps < 512 || ps > 65536 || (ps & (ps - 1)) != 0) return null;
        if (h[18] is not (1 or 2) || h[19] is not (1 or 2) || h[21] != 64 || h[22] != 32 || h[23] != 32) return null;
        uint cc = B32(h, 24), pages = B32(h, 28), vvf = B32(h, 92);
        if (pages > 0) return c.Make(pos, "sqlite", (long)pages * ps, vvf == cc);
        return c.Make(pos, "sqlite", 1 * MiB, false);
    }

    static CarveHit? Mdb(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 0x20 || h[0] != 0 || h[1] != 1 || h[2] != 0 || h[3] != 0) return null;
        string ext;
        if (Has(h, 4, "Standard Jet DB\0"u8)) ext = "mdb";
        else if (Has(h, 4, "Standard ACE DB\0"u8)) ext = "accdb";
        else return null;
        if (!c.Enabled(ext)) return null;
        int page = U32(h, 0x14) == 0 ? 2048 : 4096;
        long limit = Math.Min(c.Len, pos + c.MaxOf(ext));
        long off = pos + page;
        int pages = 1;
        for (int guard = 0; guard < 8_000_000 && off + page <= limit; guard++)
        {
            var s = c.W1.At(off, 2, 65536);
            if (s.Length < 2 || s[0] > 5 || s[1] != 1) break;
            off += page;
            pages++;
        }
        return pages >= 2 ? c.Make(pos, ext, off - pos, false) : null;
    }

    static readonly byte[] KdbxMagic = { 0x03, 0xD9, 0xA2, 0x9A, 0x67, 0xFB, 0x4B, 0xB5 };
    static readonly byte[] ClassMagic = { 0xCA, 0xFE, 0xBA, 0xBE };
    static readonly byte[] TtfMagic = { 0, 1, 0, 0 };

    static CarveHit? Kdbx(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 32 || !Has(h, 0, KdbxMagic)) return null;
        int major = U16(h, 10);
        if (major < 2 || major > 4) return null;
        return c.Make(pos, "kdbx", 8 * MiB, false);
    }

    // ================================================================ PE / ELF / class
    static bool PeMachine(int m) => m is 0x14C or 0x8664 or 0x1C0 or 0x1C4 or 0xAA64 or 0x200 or 0xEBC or 0xA641 or 0x1C2 or 0x166 or 0x5032 or 0x6264;

    static CarveHit? Pe(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h[1] != 'Z' || h.Length < 0x40) return null;
        uint lfa = U32(h, 0x3C);
        if (lfa < 0x40 || lfa > 0x10000) return null;
        var s = c.W1.At(pos + lfa, 24 + 240, 16384);
        if (s.Length < 24 || !Has(s, 0, "PE\0\0"u8)) return null;
        int machine = U16(s, 4), nsec = U16(s, 6), optSize = U16(s, 20), chr = U16(s, 22);
        uint stamp = U32(s, 8);
        if (!PeMachine(machine) || nsec < 1 || nsec > 96 || optSize < 96 || optSize > 1024) return null;
        int need = 24 + optSize + nsec * 40;
        s = c.W1.At(pos + lfa, need, need);
        if (s.Length < need) return null;
        int opt = 24, magic = U16(s, opt);
        bool plus = magic == 0x20B;
        if (magic != 0x10B && !plus) return null;
        int subsystem = U16(s, opt + 68);
        long end = U32(s, opt + 60);
        for (int i = 0; i < nsec; i++)
        {
            int o = 24 + optSize + i * 40;
            uint raw = U32(s, o + 16), ptr = U32(s, o + 20);
            if (raw != 0 && ptr != 0) end = Math.Max(end, (long)ptr + raw);
        }
        int dd = opt + (plus ? 112 : 96);
        uint nrva = U32(s, opt + (plus ? 108 : 92));
        if (nrva > 4 && dd + 40 <= 24 + optSize)
        {
            uint co = U32(s, dd + 32), cs = U32(s, dd + 36);
            if (co != 0 && cs != 0) end = Math.Max(end, (long)co + cs);
        }
        if (end < 0x200 || end > c.MaxOf("exe")) return null;
        string ext = subsystem == 1 ? "sys" : (chr & 0x2000) != 0 ? "dll" : "exe";
        if (!c.Enabled(ext)) return null;
        return c.Make(pos, ext, end, true, FromUnix(stamp));
    }

    static ulong R64(ReadOnlySpan<byte> s, int o, bool le) => le ? U64(s, o) : B64(s, o);

    static CarveHit? Elf(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 64 || !Has(h, 1, "ELF"u8) || (h[4] != 1 && h[4] != 2) || (h[5] != 1 && h[5] != 2) || h[6] != 1 || !c.Enabled("elf")) return null;
        bool le = h[5] == 1, is64 = h[4] == 2;
        int type = R16(h, 16, le), machine = R16(h, 18, le);
        if (type < 1 || type > 4 || machine == 0 || R32(h, 20, le) != 1) return null;
        ulong phoff, shoff; int phentsize, phnum, shentsize, shnum, ehsize;
        if (is64)
        {
            phoff = R64(h, 32, le); shoff = R64(h, 40, le); ehsize = R16(h, 52, le);
            phentsize = R16(h, 54, le); phnum = R16(h, 56, le); shentsize = R16(h, 58, le); shnum = R16(h, 60, le);
        }
        else
        {
            phoff = R32(h, 28, le); shoff = R32(h, 32, le); ehsize = R16(h, 40, le);
            phentsize = R16(h, 42, le); phnum = R16(h, 44, le); shentsize = R16(h, 46, le); shnum = R16(h, 48, le);
        }
        if (ehsize != (is64 ? 64 : 52)) return null;
        long max = c.MaxOf("elf");
        long end = ehsize;
        bool exact = false;
        if (phnum > 0 && phoff >= (ulong)ehsize && phoff < (ulong)max && phentsize >= (is64 ? 56 : 32))
        {
            end = Math.Max(end, (long)phoff + (long)phentsize * phnum);
            int cnt = Math.Min((int)phnum, 256);
            var t = c.W1.At(pos + (long)phoff, phentsize * cnt, phentsize * cnt);
            for (int i = 0; i < cnt && (i + 1) * phentsize <= t.Length; i++)
            {
                int o = i * phentsize;
                ulong off = is64 ? R64(t, o + 8, le) : R32(t, o + 4, le), fsz = is64 ? R64(t, o + 32, le) : R32(t, o + 16, le);
                if (off < (ulong)max && fsz < (ulong)max && off + fsz <= (ulong)max) end = Math.Max(end, (long)(off + fsz));
            }
            exact = true;
        }
        if (shnum > 0 && shoff >= (ulong)ehsize && shoff < (ulong)max && shentsize >= (is64 ? 64 : 40))
        {
            end = Math.Max(end, (long)shoff + (long)shentsize * shnum);
            int cnt = Math.Min((int)shnum, 2048);
            var t = c.W1.At(pos + (long)shoff, shentsize * cnt, shentsize * cnt);
            for (int i = 0; i < cnt && (i + 1) * shentsize <= t.Length; i++)
            {
                int o = i * shentsize;
                uint st = R32(t, o + 4, le);
                if (st == 0 || st == 8) continue;
                ulong off = is64 ? R64(t, o + 24, le) : R32(t, o + 16, le), sz = is64 ? R64(t, o + 32, le) : R32(t, o + 20, le);
                if (off < (ulong)max && sz < (ulong)max && off + sz <= (ulong)max) end = Math.Max(end, (long)(off + sz));
            }
            exact = true;
        }
        if (end < 64) return null;
        return c.Make(pos, "elf", end, exact);
    }

    static int ClassAttrs(ReadOnlySpan<byte> d, int p)
    {
        if (p + 2 > d.Length) return -1;
        int n = B16(d, p);
        p += 2;
        for (int i = 0; i < n; i++)
        {
            if (p + 6 > d.Length) return -1;
            long len = B32(d, p + 2);
            long np = p + 6 + len;
            if (np > d.Length) return -1;
            p = (int)np;
        }
        return p;
    }

    static int ClassMembers(ReadOnlySpan<byte> d, int p)
    {
        if (p + 2 > d.Length) return -1;
        int n = B16(d, p);
        p += 2;
        for (int i = 0; i < n; i++)
        {
            if (p + 6 > d.Length) return -1;
            p = ClassAttrs(d, p + 6);
            if (p < 0) return -1;
        }
        return p;
    }

    static int ClassEnd(ReadOnlySpan<byte> d)
    {
        if (d.Length < 12) return -1;
        int cpc = B16(d, 8), p = 10;
        if (cpc < 2) return -1;
        for (int i = 1; i < cpc; i++)
        {
            if (p >= d.Length) return -1;
            switch (d[p])
            {
                case 1: if (p + 3 > d.Length) return -1; p += 3 + B16(d, p + 1); break;
                case 3: case 4: case 9: case 10: case 11: case 12: case 17: case 18: p += 5; break;
                case 5: case 6: p += 9; i++; break;
                case 7: case 8: case 16: case 19: case 20: p += 3; break;
                case 15: p += 4; break;
                default: return -1;
            }
        }
        if (p + 8 > d.Length) return -1;
        p += 6;
        int ic = B16(d, p);
        p += 2 + ic * 2;
        p = ClassMembers(d, p);          // fields
        if (p < 0) return -1;
        p = ClassMembers(d, p);          // methods
        if (p < 0) return -1;
        return ClassAttrs(d, p);         // class attributes
    }

    static CarveHit? JavaClass(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 32 || !Has(h, 0, ClassMagic)) return null;
        int major = B16(h, 6);
        if (major < 45 || major > 80 || !c.Enabled("class")) return null;
        var blk = c.Block(pos, Carver.BigSize);
        int end = ClassEnd(blk);
        return end > 24 ? c.Make(pos, "class", end, true) : null;
    }

    // ================================================================ fonts
    static CarveHit? Sfnt(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        bool otto = Has(h, 0, "OTTO"u8);
        if (!otto && !(Has(h, 0, TtfMagic) || Has(h, 0, "true"u8))) return null;
        int n = B16(h, 4);
        if (n < 4 || n > 80 || h.Length < 12 + 16 * n) return null;
        int sel = 31 - System.Numerics.BitOperations.LeadingZeroCount((uint)n), range = 16 << sel;
        if (B16(h, 6) != range || B16(h, 8) != sel || B16(h, 10) != n * 16 - range) return null;
        string ext = otto ? "otf" : "ttf";
        if (!c.Enabled(ext)) return null;
        long end = 12 + 16 * n;
        bool head = false;
        long max = c.MaxOf(ext);
        for (int i = 0; i < n; i++)
        {
            int o = 12 + i * 16;
            if (!IsPrintable4(h, o)) return null;
            uint off = B32(h, o + 8), len = B32(h, o + 12);
            if (off < 12 + 16 * n || off > max || len > max) return null;
            if (Has(h, o, "head"u8)) head = true;
            end = Math.Max(end, (long)off + len);
        }
        if (!head) return null;
        return c.Make(pos, ext, (end + 3) & ~3L, true);
    }

    static CarveHit? Woff(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        bool v2 = Has(h, 0, "wOF2"u8);
        if (h.Length < 48 || !(v2 || Has(h, 0, "wOFF"u8))) return null;
        uint len = B32(h, 8);
        int tables = B16(h, 12);
        if (len < 44 || tables == 0 || tables > 512 || (!v2 && B16(h, 14) != 0)) return null;
        return c.Make(pos, v2 ? "woff2" : "woff", len, true);
    }

    // ================================================================ torrent / lnk / registry / event log / blender / dwg / vmdk
    static CarveHit? Torrent(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 32 || !(Has(h, 0, "d8:announce"u8) || Has(h, 0, "d4:infod"u8)) || !c.Enabled("torrent")) return null;
        var d = c.Block(pos, Carver.BigSize);
        int i = 0, depth = 0;
        while (i < d.Length)
        {
            byte b = d[i];
            if (b == 'd' || b == 'l') { depth++; i++; }
            else if (b == 'e')
            {
                i++;
                if (--depth == 0) return c.Make(pos, "torrent", i, true);
            }
            else if (b == 'i')
            {
                i++;
                if (i < d.Length && d[i] == '-') i++;
                int digits = 0;
                while (i < d.Length && d[i] >= '0' && d[i] <= '9') { i++; digits++; }
                if (digits == 0 || i >= d.Length || d[i] != 'e') return null;
                i++;
            }
            else if (b >= '0' && b <= '9')
            {
                long len = 0;
                int digits = 0;
                while (i < d.Length && d[i] >= '0' && d[i] <= '9') { len = len * 10 + (d[i] - '0'); i++; digits++; if (digits > 10) return null; }
                if (i >= d.Length || d[i] != ':') return null;
                i++;
                if (len > d.Length - i) return c.Make(pos, "torrent", d.Length, false);
                i += (int)len;
            }
            else return null;
        }
        return c.Make(pos, "torrent", d.Length, false);
    }

    static readonly byte[] LnkMagic = { 0x4C, 0, 0, 0, 0x01, 0x14, 0x02, 0, 0, 0, 0, 0, 0xC0, 0, 0, 0, 0, 0, 0, 0x46 };

    static CarveHit? Lnk(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 0x4C || !Has(h, 0, LnkMagic) || !c.Enabled("lnk")) return null;
        uint flags = U32(h, 0x14);
        if ((flags & 0xFFFF0000u) != 0 && (flags & 0x80000000u) != 0) return null;
        DateTime? ts = FromFileTime(U64(h, 0x2C));
        long off = 0x4C;
        if ((flags & 1) != 0)
        {
            var s = c.W1.At(pos + off, 2, 4096);
            if (s.Length < 2) return null;
            off += 2 + U16(s, 0);
        }
        if ((flags & 2) != 0)
        {
            var s = c.W1.At(pos + off, 4, 4096);
            if (s.Length < 4) return null;
            uint l = U32(s, 0);
            if (l < 0x1C || l > 65536) return null;
            off += l;
        }
        bool uni = (flags & 0x80) != 0;
        foreach (uint bit in new uint[] { 4, 8, 0x10, 0x20, 0x40 })
        {
            if ((flags & bit) == 0) continue;
            var s = c.W1.At(pos + off, 2, 4096);
            if (s.Length < 2) return null;
            off += 2 + U16(s, 0) * (uni ? 2 : 1);
        }
        for (int i = 0; i < 64; i++)
        {
            var s = c.W1.At(pos + off, 4, 4096);
            if (s.Length < 4) return c.Make(pos, "lnk", off, false, ts);
            uint sz = U32(s, 0);
            if (sz < 4) { off += 4; break; }
            if (sz > 65536) break;
            off += sz;
        }
        return c.Make(pos, "lnk", off, true, ts);
    }

    static CarveHit? Regf(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 0x60 || !Has(h, 0, "regf"u8)) return null;
        if (U32(h, 20) != 1 || U32(h, 24) < 2 || U32(h, 24) > 6 || U32(h, 28) != 0 || U32(h, 32) != 1) return null;
        uint bins = U32(h, 0x28);
        if (bins == 0 || (bins & 0xFFF) != 0 || bins > c.MaxOf("regf")) return null;
        return c.Make(pos, "regf", 4096L + bins, true, FromFileTime(U64(h, 12)));
    }

    static CarveHit? Evtx(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 128 || !Has(h, 0, "ElfFile\0"u8) || U32(h, 32) != 128 || U16(h, 38) != 3 || U16(h, 40) != 4096) return null;
        int chunks = U16(h, 42);
        if (chunks == 0) return null;
        return c.Make(pos, "evtx", 4096L + chunks * 65536L, true);
    }

    static CarveHit? Blend(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 32 || !Has(h, 0, "BLENDER"u8) || !c.Enabled("blend")) return null;
        if (h[7] >= '0' && h[7] <= '9' && h[8] >= '0' && h[8] <= '9' && h[9] == '-')
            return c.Make(pos, "blend", 64 * MiB, false);                 // v1 header (Blender 5+): size not derivable here
        if ((h[7] != '_' && h[7] != '-') || (h[8] != 'v' && h[8] != 'V')) return null;
        for (int i = 9; i < 12; i++) if (h[i] < '0' || h[i] > '9') return null;
        int ptr = h[7] == '_' ? 4 : 8, bh = 16 + ptr;
        bool le = h[8] == 'v';
        long limit = Math.Min(c.Len, pos + c.MaxOf("blend"));
        long off = pos + 12;
        for (int guard = 0; guard < 20_000_000 && off + bh <= limit; guard++)
        {
            var s = c.W1.At(off, bh, 65536);
            if (s.Length < bh) break;
            bool codeOk = true;
            for (int i = 0; i < 4; i++) if (s[i] != 0 && (s[i] < 0x20 || s[i] > 0x7E)) { codeOk = false; break; }
            if (!codeOk) break;
            uint sz = R32(s, 4, le);
            if (Has(s, 0, "ENDB"u8)) return c.Make(pos, "blend", off + bh - pos, true);
            if (sz > 1u << 30 || off + bh + sz > limit) break;
            off += bh + sz;
        }
        return off - pos > 12 ? c.Make(pos, "blend", off - pos, false) : null;
    }

    static CarveHit? Dwg(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 32 || !Has(h, 0, "AC10"u8) || h[4] < '0' || h[4] > '3' || h[5] < '0' || h[5] > '9') return null;
        int v = (h[4] - '0') * 10 + (h[5] - '0');
        if (v is not (6 or 9 or 12 or 14 or 15 or 18 or 21 or 24 or 27 or 32)) return null;
        if (v >= 12) for (int i = 6; i < 11; i++) if (h[i] != 0) return null;
        return c.Make(pos, "dwg", 8 * MiB, false);
    }

    static CarveHit? Vmdk(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 80 || !Has(h, 0, "KDMV"u8)) return null;
        uint ver = U32(h, 4), grain = U32(h, 20), gtes = U32(h, 44);
        ulong cap = U64(h, 12), over = U64(h, 68);
        if (ver < 1 || ver > 3 || grain < 8 || (grain & (grain - 1)) != 0 || cap == 0 || cap > (1UL << 40) || gtes == 0 || gtes > 1 << 16) return null;
        long est = (long)Math.Min((cap + over) * 512, (ulong)c.MaxOf("vmdk"));
        return c.Make(pos, "vmdk", est, false);
    }

    // ================================================================ svg / html / xml
    static CarveHit? Markup(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 64 || pos < c.StreamEnd || !TextHeadOk(h, 40)) return null;
        string ext;
        if (Has(h, 0, "<?xml"u8) && (h[5] == ' ' || h[5] == '\t' || h[5] == '\r' || h[5] == '\n'))
            ext = h[..Math.Min(h.Length, 4096)].IndexOf("<svg"u8) >= 0 ? "svg" : "xml";
        else if (Has(h, 0, "<svg"u8) && (h[4] == ' ' || h[4] == '>' || h[4] == '\r' || h[4] == '\n' || h[4] == '\t')) ext = "svg";
        else if (StartsWithIC(h, "<!doctype html"u8) || StartsWithIC(h, "<html"u8)) ext = "html";
        else return null;
        if (!c.Enabled(ext)) return null;
        long max = c.MaxOf(ext);
        long end;
        if (ext == "svg" || ext == "html")
        {
            bool svg = ext == "svg";
            if (pos < (svg ? c.SvgFailEnd : c.HtmlFailEnd)) return null;
            end = c.MarkerEnd(pos, svg ? "</svg>"u8 : "</html>"u8, max, !svg, true, out long stopped);
            if (end > 0)
            {
                var s = c.W1.At(end, 2, 4096);
                if (s.Length > 0 && s[0] == '\r') end += s.Length > 1 && s[1] == '\n' ? 2 : 1;
                else if (s.Length > 0 && s[0] == '\n') end++;
                return c.Make(pos, ext, end - pos, true);
            }
            if (svg) c.SvgFailEnd = stopped; else c.HtmlFailEnd = stopped;
            if (svg) return null;
        }
        end = c.TextEnd(pos, max);
        return end - pos >= 100 ? c.MakeStream(pos, ext, end - pos, false) : null;
    }
}
