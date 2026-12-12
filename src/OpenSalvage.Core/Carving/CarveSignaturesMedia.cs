// M4 carving: video and audio containers.
using System.Text;
using static OpenSalvage.Core.Carving.CarveU;

namespace OpenSalvage.Core.Carving;

internal static partial class CarveSignatures
{
    internal static void RegisterMedia(CarveReg r)
    {
        const FileCategory V = FileCategory.Video, A = FileCategory.Audio;
        r.T("mp4", "MP4 video", V, 64 * GiB);
        r.T("m4v", "M4V video", V, 64 * GiB);
        r.T("mov", "QuickTime movie", V, 64 * GiB);
        r.T("3gp", "3GP video", V, 16 * GiB);
        r.T("3g2", "3G2 video", V, 16 * GiB);
        r.T("avi", "AVI video", V, 64 * GiB);
        r.T("mkv", "Matroska video", V, 64 * GiB);
        r.T("webm", "WebM video", V, 64 * GiB);
        r.T("wmv", "Windows Media video", V, 64 * GiB);
        r.T("flv", "Flash video", V, 16 * GiB);
        r.T("mpg", "MPEG video", V, 16 * GiB);
        r.T("vob", "DVD video object", V, 16 * GiB);
        r.T("ts", "MPEG transport stream", V, 16 * GiB);
        r.T("mts", "AVCHD video (MTS)", V, 16 * GiB);
        r.T("m2ts", "Blu-ray/AVCHD video (M2TS)", V, 16 * GiB);
        r.T("swf", "Flash movie", V, 256 * MiB);
        r.T("ogv", "Ogg video", V, 16 * GiB);
        r.T("mp3", "MP3 audio", A, 1 * GiB);
        r.T("wav", "WAV audio", A, 4 * GiB);
        r.T("aiff", "AIFF audio", A, 4 * GiB);
        r.T("flac", "FLAC audio", A, 2 * GiB);
        r.T("ogg", "Ogg audio", A, 2 * GiB);
        r.T("opus", "Opus audio", A, 1 * GiB);
        r.T("m4a", "MPEG-4 audio", A, 8 * GiB);
        r.T("wma", "Windows Media audio", A, 4 * GiB);
        r.T("mid", "MIDI music", A, 16 * MiB);
        r.T("amr", "AMR audio", A, 64 * MiB);
        r.T("ape", "Monkey's Audio", A, 1 * GiB);

        const string Bm = "mp4 m4v mov 3gp 3g2 m4a heic avif cr3";
        r.S(Bm, Bmff, 0x00);
        r.G(CarveGate.Bmff4, Bm, Bmff);
        r.S("avi wav webp", Riff, 'R');
        r.S("aiff", Aiff, 'F');
        r.S("mkv webm", Mkv, 0x1A);
        r.S("wmv wma", Asf, 0x30);
        r.S("flv", Flv, 'F');
        r.S("mpg vob", Mpg, 0x00);
        r.S("ts", Ts, 0x47);
        r.G(CarveGate.M2ts4, "mts m2ts", M2ts);
        r.S("swf", Swf, 'F', 'C', 'Z');
        r.S("mp3", Mp3Sync, 0xFF);
        r.S("mp3", Id3Mp3, 'I');
        r.S("flac", Flac, 'f');
        r.S("ogg opus ogv", Ogg, 'O');
        r.S("mid", Midi, 'M');
        r.S("amr", Amr, '#');
        r.S("ape", Ape, 'M');
    }

    // ================================================================ ISO base media (mp4 / mov / 3gp / m4a / heic / avif / cr3)
    static uint Fcc(string s) => B32(Encoding.ASCII.GetBytes(s), 0);
    static readonly uint FtypF = Fcc("ftyp"), MoovF = Fcc("moov"), MdatF = Fcc("mdat"), FreeF = Fcc("free"), SkipF = Fcc("skip"),
                         WideF = Fcc("wide"), MetaF = Fcc("meta"), MoofF = Fcc("moof");
    static readonly HashSet<uint> BmffTop = new()
    {
        FtypF, MoovF, MdatF, FreeF, SkipF, WideF, MetaF, MoofF,
        Fcc("uuid"), Fcc("pnot"), Fcc("mfra"), Fcc("sidx"), Fcc("ssix"), Fcc("styp"), Fcc("prft"), Fcc("pdin"),
        Fcc("junk"), Fcc("PICT"), Fcc("udta"), Fcc("XMP_"), Fcc("thmb"), Fcc("cdat"), Fcc("idat"),
    };

    static string BmffExt(ReadOnlySpan<byte> major, ReadOnlySpan<byte> compat)
    {
        string b = Encoding.ASCII.GetString(major);
        switch (b)
        {
            case "qt  ": return "mov";
            case "M4A ": case "M4B ": case "M4P ": case "F4A ": return "m4a";
            case "M4V ": case "M4VH": case "M4VP": return "m4v";
            case "heic": case "heix": case "hevc": case "hevx": case "heim": case "heis": case "hevm": case "hevs": return "heic";
            case "avif": case "avis": return "avif";
            case "crx ": return "cr3";
            case "mif1": case "msf1": case "heif":
                for (int i = 0; i + 4 <= compat.Length; i += 4)
                {
                    var cb = compat.Slice(i, 4);
                    if (cb.SequenceEqual("avif"u8) || cb.SequenceEqual("avis"u8)) return "avif";
                    if (cb.SequenceEqual("crx "u8)) return "cr3";
                }
                return "heic";
        }
        if (b.StartsWith("3g2")) return "3g2";
        if (b.StartsWith("3g")) return "3gp";
        if (b == "jp2 " || b == "jpm " || b == "jpx ") return "";
        return "mp4";
    }

    static CarveHit? Bmff(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        uint sz = B32(h, 0), typ = B32(h, 4);
        string ext;
        if (typ == FtypF)
        {
            if (sz < 16 || sz > 1024 || (sz & 3) != 0 || sz > h.Length || !IsPrintable4(h, 8)) return null;
            ext = BmffExt(h.Slice(8, 4), h.Slice(16, (int)sz - 16));
            if (ext.Length == 0) return null;
        }
        else if (typ == MoovF)
        {
            if (sz < 16 || !Has(h, 12, "mvhd"u8)) return null;
            ext = "mov";
        }
        else if (typ == MdatF) ext = "mov";
        else if (typ == WideF || typ == FreeF || typ == SkipF)
        {
            if (sz < 8 || sz > 16 * MiB) return null;
            var n = c.W1.At(pos + sz, 8, 4096);
            if (n.Length < 8) return null;
            uint nt = B32(n, 4);
            if (nt != MoovF && nt != MdatF && nt != WideF) return null;
            ext = "mov";
        }
        else return null;
        if (!c.Enabled(ext)) return null;

        bool firstIsFtyp = typ == FtypF;
        long limit = Math.Min(c.Len, pos + c.MaxOf(ext));
        long off = pos;
        bool moov = false, mdat = false, moof = false, meta = false, openEnd = false, trunc = false;
        int atoms = 0;
        DateTime? ts = null;
        for (int guard = 0; guard < 3_000_000 && off < limit; guard++)
        {
            var s = c.W1.At(off, 16, 16384);
            if (s.Length < 8) break;
            ulong asz = B32(s, 0);
            uint t = B32(s, 4);
            if (!BmffTop.Contains(t) || (t == FtypF && atoms > 0)) break;
            if (asz == 1)
            {
                if (s.Length < 16) break;
                asz = B64(s, 8);
                if (asz < 16) break;
            }
            else if (asz == 0) { asz = (ulong)(c.Len - off); openEnd = true; }
            else if (asz < 8) break;
            if (asz > (ulong)(limit - off)) { asz = (ulong)(limit - off); trunc = true; }
            if (t == MoovF)
            {
                moov = true;
                if (ts == null)
                {
                    var m = c.W1.At(off + 8, 24, 4096);
                    if (m.Length >= 24 && Has(m, 4, "mvhd"u8))
                    {
                        ulong secs = m[8] == 1 ? B64(m, 12) : B32(m, 12);
                        if (secs > 2082844800UL && secs < 2082844800UL + 4_200_000_000UL) ts = FromUnix((long)(secs - 2082844800UL));
                    }
                }
            }
            else if (t == MdatF) mdat = true;
            else if (t == MoofF) moof = true;
            else if (t == MetaF) meta = true;
            off += (long)asz;
            atoms++;
            if (openEnd || trunc) break;
        }
        if (firstIsFtyp) { if (atoms < 2 || !(moov || mdat || moof || meta)) return null; }
        else if (!moov) return null;
        bool exact = (moov || moof || meta) && !openEnd && !trunc;
        return c.Make(pos, ext, off - pos, exact, ts);
    }

    // ================================================================ RIFF: avi / wav / webp
    static CarveHit? Riff(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 44 || !Has(h, 0, "RIFF"u8)) return null;
        uint sz = U32(h, 4);
        if (Has(h, 8, "AVI "u8))
        {
            if (!Has(h, 12, "LIST"u8) || !Has(h, 20, "hdrl"u8) || sz < 200 || !c.Enabled("avi")) return null;
            long end = 8L + sz + (sz & 1);
            for (int i = 0; i < 256 && pos + end < c.Len; i++)
            {
                var s = c.W1.At(pos + end, 12, 4096);
                if (s.Length < 12 || !Has(s, 0, "RIFF"u8) || !Has(s, 8, "AVIX"u8)) break;
                uint z = U32(s, 4);
                end += 8L + z + (z & 1);
            }
            return c.Make(pos, "avi", end, true);
        }
        if (Has(h, 8, "WAVE"u8))
        {
            if (!Has(h, 12, "fmt "u8) || !c.Enabled("wav")) return null;
            uint fl = U32(h, 16);
            if (fl is not (16 or 18 or 20 or 40)) return null;
            int ch = U16(h, 22);
            uint sr = U32(h, 24);
            if (ch < 1 || ch > 64 || sr < 1000 || sr > 768000 || U16(h, 34) > 64) return null;
            if (sz >= 36 && sz < 0xFFFFFFF0u) return c.Make(pos, "wav", 8L + sz + (sz & 1), true);
            // streamed/unfinalised header: find the data chunk
            long off = pos + 20 + fl + (fl & 1);
            for (int i = 0; i < 64; i++)
            {
                var s = c.W1.At(off, 8, 4096);
                if (s.Length < 8 || !IsPrintable4(s, 0)) break;
                uint l = U32(s, 4);
                if (Has(s, 0, "data"u8)) return c.Make(pos, "wav", off + 8 + l - pos, false);
                off += 8L + l + (l & 1);
            }
            return null;
        }
        if (Has(h, 8, "WEBP"u8))
        {
            if (!(Has(h, 12, "VP8 "u8) || Has(h, 12, "VP8L"u8) || Has(h, 12, "VP8X"u8)) || sz < 12 || !c.Enabled("webp")) return null;
            return c.Make(pos, "webp", 8L + sz + (sz & 1), true);
        }
        return null;
    }

    static CarveHit? Aiff(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 32 || !Has(h, 0, "FORM"u8) || !(Has(h, 8, "AIFF"u8) || Has(h, 8, "AIFC"u8))) return null;
        uint sz = B32(h, 4);
        if (sz < 30 || !Has(h, 12, "COMM"u8)) return null;
        return c.Make(pos, "aiff", 8L + sz + (sz & 1), true);
    }

    // ================================================================ Matroska / WebM
    static bool EbmlVint(ReadOnlySpan<byte> s, int o, bool keepMarker, out ulong val, out int len, out bool unknown)
    {
        val = 0; len = 0; unknown = false;
        if (o < 0 || o >= s.Length) return false;
        byte b = s[o];
        if (b == 0) return false;
        int l = System.Numerics.BitOperations.LeadingZeroCount((uint)b) - 24 + 1;
        if (l > 8 || o + l > s.Length) return false;
        int mask = 0xFF >> l;
        ulong v = keepMarker ? b : (ulong)(b & mask);
        bool ones = (b & mask) == mask;
        for (int i = 1; i < l; i++)
        {
            v = (v << 8) | s[o + i];
            if (s[o + i] != 0xFF) ones = false;
        }
        val = v; len = l; unknown = !keepMarker && ones;
        return true;
    }

    static readonly HashSet<ulong> MkvTop = new()
    {
        0x114D9B74, 0x1549A966, 0x1654AE6B, 0x1F43B675, 0x1C53BB6B, 0x1254C367, 0x1043A770, 0x1941A469,
        0xEC, 0xBF, 0xE7, 0xA3, 0xA0, 0xAB, 0xA7,
    };

    static CarveHit? Mkv(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 64 || !Has(h, 0, EbmlMagic)) return null;
        if (!EbmlVint(h, 4, false, out ulong hsz, out int l1, out _) || hsz < 4 || hsz > 512) return null;
        int p = 4 + l1, endp = p + (int)hsz;
        if (endp > h.Length) return null;
        string? doc = null;
        while (p < endp)
        {
            if (!EbmlVint(h, p, true, out ulong id, out int il, out _)) break;
            p += il;
            if (!EbmlVint(h, p, false, out ulong esz, out int sl, out _)) break;
            p += sl;
            if (esz > (ulong)(endp - p)) break;
            if (id == 0x4282) doc = Encoding.ASCII.GetString(h.Slice(p, (int)esz));
            p += (int)esz;
        }
        if (doc != "webm" && doc != "matroska") return null;
        string ext = doc == "webm" ? "webm" : "mkv";
        if (!c.Enabled(ext)) return null;
        long segOff = pos + endp;
        var s = c.W1.At(segOff, 16, 4096);
        if (s.Length < 6 || !Has(s, 0, MkvSegment)) return null;
        if (!EbmlVint(s, 4, false, out ulong segSize, out int sl2, out bool unk)) return null;
        long dataStart = segOff + 4 + sl2;
        if (!unk)
        {
            if (segSize > (ulong)(1L << 50)) return null;
            return c.Make(pos, ext, dataStart - pos + (long)segSize, true);
        }
        long limit = Math.Min(c.Len, pos + c.MaxOf(ext));
        long off = dataStart;
        bool cluster = false, unkCluster = false, ended = false;
        for (int guard = 0; guard < 20_000_000 && off < limit; guard++)
        {
            var e = c.W1.At(off, 16, 16384);
            if (e.Length < 2) break;
            if (!EbmlVint(e, 0, true, out ulong id, out int il, out _) || !MkvTop.Contains(id)) { ended = true; break; }
            if (!EbmlVint(e, il, false, out ulong esz, out int sl, out bool eunk)) { ended = true; break; }
            if (id == 0x1F43B675) cluster = true;
            if (eunk)
            {
                if (id != 0x1F43B675) { ended = true; break; }
                unkCluster = true;
                off += il + sl;
                continue;
            }
            if (esz > (ulong)(limit - off)) { off = limit; break; }
            off += il + sl + (long)esz;
        }
        return c.Make(pos, ext, off - pos, ended && cluster && !unkCluster);
    }

    // ================================================================ ASF (wmv / wma)
    static readonly byte[] AsfHeaderGuid = { 0x30, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11, 0xA6, 0xD9, 0x00, 0xAA, 0x00, 0x62, 0xCE, 0x6C };
    static readonly byte[] AsfFileProps = { 0xA1, 0xDC, 0xAB, 0x8C, 0x47, 0xA9, 0xCF, 0x11, 0x8E, 0xE4, 0x00, 0xC0, 0x0C, 0x20, 0x53, 0x65 };
    static readonly byte[] AsfStreamProps = { 0x91, 0x07, 0xDC, 0xB7, 0xB7, 0xA9, 0xCF, 0x11, 0x8E, 0xE4, 0x00, 0xC0, 0x0C, 0x20, 0x53, 0x65 };
    static readonly byte[] AsfVideo = { 0xC0, 0xEF, 0x19, 0xBC, 0x4D, 0x5B, 0xCF, 0x11, 0xA8, 0xFD, 0x00, 0x80, 0x5F, 0x5C, 0x44, 0x2B };

    static CarveHit? Asf(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 30 || !Has(h, 0, AsfHeaderGuid)) return null;
        ulong hdr = U64(h, 16);
        uint n = U32(h, 24);
        if (hdr < 30 || hdr > 16 * MiB || n == 0 || n > 1000 || h[28] != 1 || h[29] != 2) return null;
        long off = 30;
        ulong fileSize = 0;
        bool video = false;
        DateTime? ts = null;
        for (uint i = 0; i < n && off + 24 <= (long)hdr; i++)
        {
            var s = c.W1.At(pos + off, 64, 8192);
            if (s.Length < 24) return null;
            ulong osz = U64(s, 16);
            if (osz < 24 || osz > hdr - (ulong)off) return null;
            if (Has(s, 0, AsfFileProps) && osz >= 104 && s.Length >= 56) { fileSize = U64(s, 40); ts = FromFileTime(U64(s, 48)); }
            else if (Has(s, 0, AsfStreamProps) && s.Length >= 40 && Has(s, 24, AsfVideo)) video = true;
            off += (long)osz;
        }
        if (fileSize < hdr || fileSize > (ulong)(1L << 50)) return null;
        return c.Make(pos, video ? "wmv" : "wma", (long)fileSize, true, ts);
    }

    // ================================================================ FLV
    static CarveHit? Flv(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 32 || !Has(h, 0, "FLV\x01"u8) || (h[4] & 0xFA) != 0 || h[4] == 0 || B32(h, 5) != 9 || B32(h, 9) != 0) return null;
        if (!c.Enabled("flv")) return null;
        long limit = Math.Min(c.Len, pos + c.MaxOf("flv"));
        long off = pos + 13;
        int tags = 0;
        bool ended = false;
        for (int guard = 0; guard < 50_000_000 && off + 15 <= limit; guard++)
        {
            var s = c.W1.At(off, 15, 65536);
            if (s.Length < 15) break;
            byte type = s[0];
            uint dsz = (uint)(s[1] << 16 | s[2] << 8 | s[3]);
            if ((type != 8 && type != 9 && type != 18) || s[8] != 0 || s[9] != 0 || s[10] != 0) { ended = true; break; }
            long tagEnd = off + 11 + dsz;
            if (tagEnd + 4 > limit) break;
            var pt = c.W1.At(tagEnd, 4, 65536);
            if (pt.Length < 4 || B32(pt, 0) != 11 + dsz) { ended = true; break; }
            off = tagEnd + 4;
            tags++;
        }
        if (tags < 1) return null;
        return c.Make(pos, "flv", off - pos, ended);
    }

    // ================================================================ MPEG program stream (mpg / vob)
    static int MpgPackLen(ReadOnlySpan<byte> s)
    {
        if (s.Length < 14 || s[0] != 0 || s[1] != 0 || s[2] != 1 || s[3] != 0xBA) return 0;
        if ((s[4] & 0xC0) == 0x40)
        {
            if ((s[4] & 4) == 0 || (s[6] & 4) == 0 || (s[8] & 4) == 0 || (s[9] & 1) == 0 || (s[12] & 3) != 3) return 0;
            return 14 + (s[13] & 7);
        }
        if ((s[4] & 0xF0) == 0x20)
        {
            if ((s[4] & 1) == 0 || (s[6] & 1) == 0 || (s[8] & 1) == 0 || (s[9] & 0x80) == 0 || (s[11] & 1) == 0) return 0;
            return 12;
        }
        return 0;
    }

    static CarveHit? Mpg(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 32 || h[0] != 0 || h[1] != 0 || h[2] != 1 || h[3] != 0xBA) return null;
        int pl = MpgPackLen(h);
        if (pl == 0 || pos < c.StreamEnd || (!c.Enabled("mpg") && !c.Enabled("vob"))) return null;
        long limit = Math.Min(c.Len, pos + c.MaxOf("mpg"));
        long off = pos + pl;
        int pes = 0;
        bool nav = false, ended = false, av = false;
        for (int guard = 0; guard < 100_000_000 && off + 6 <= limit; guard++)
        {
            var s = c.W1.At(off, 16, 65536);
            if (s.Length < 6 || s[0] != 0 || s[1] != 0 || s[2] != 1) break;
            byte code = s[3];
            if (code == 0xB9) { off += 4; ended = true; break; }
            if (code == 0xBA)
            {
                int l = MpgPackLen(s);
                if (l == 0) break;
                off += l;
                continue;
            }
            bool isPes = code == 0xBB || code == 0xBC || code == 0xBD || code == 0xBE || code == 0xBF || (code >= 0xC0 && code <= 0xEF) || (code >= 0xF0 && code <= 0xFF && code != 0xFC);
            if (!isPes) break;
            int len = B16(s, 4);
            if (len == 0) break;
            if (code == 0xBF) nav = true;
            if (code >= 0xC0 && code <= 0xEF) av = true;
            off += 6 + len;
            pes++;
        }
        if (pes < 3 || !av && !nav) return null;
        string ext = nav && c.Enabled("vob") || !c.Enabled("mpg") ? "vob" : "mpg";
        return c.MakeStream(pos, ext, off - pos, ended);
    }

    // ================================================================ MPEG transport streams
    static CarveHit? Ts(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h[0] != 0x47 || h.Length < 188 * 8 + 1 || h[188] != 0x47 || pos < c.StreamEnd || !c.Enabled("ts")) return null;
        for (int k = 0; k < 8; k++)
        {
            int o = k * 188;
            if (h[o] != 0x47 || (h[o + 1] & 0x80) != 0 || (h[o + 3] & 0x30) == 0) return null;
        }
        return TsWalk(c, pos, 0, 188, "ts");
    }

    static CarveHit? M2ts(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 192 * 8 + 5 || h[4] != 0x47 || h[196] != 0x47 || pos < c.StreamEnd) return null;
        for (int k = 0; k < 8; k++)
        {
            int o = k * 192;
            if ((h[o] & 0xC0) != 0 || h[o + 4] != 0x47 || (h[o + 5] & 0x80) != 0 || (h[o + 7] & 0x30) == 0) return null;
        }
        string ext = c.Enabled("m2ts") ? "m2ts" : "mts";
        if (!c.Enabled(ext)) return null;
        return TsWalk(c, pos, 4, 192, ext);
    }

    static CarveHit? TsWalk(Carver c, long pos, int syncOff, int stride, string ext)
    {
        long limit = Math.Min(c.Len, pos + c.MaxOf(ext));
        long packets = 0, off = pos;
        int blockPackets = (Carver.BigSize / stride);
        while (off + stride <= limit)
        {
            var blk = c.Block(off, (int)Math.Min((long)blockPackets * stride, limit - off));
            int n = blk.Length / stride;
            if (n == 0) break;
            int i = 0;
            for (; i < n; i++) if (blk[i * stride + syncOff] != 0x47) break;
            packets += i;
            if (i < n) break;
            off += (long)n * stride;
        }
        if (packets < 8) return null;
        return c.MakeStream(pos, ext, packets * stride, false);
    }

    // ================================================================ SWF
    static CarveHit? Swf(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 32 || h[1] != 'W' || h[2] != 'S' || (h[0] != 'F' && h[0] != 'C' && h[0] != 'Z')) return null;
        byte ver = h[3];
        uint len = U32(h, 4);
        if (ver < 1 || ver > 60 || len < 21 || len > 512 * MiB) return null;
        if (h[0] == 'F')
        {
            int nb = h[8] >> 3;
            if (nb < 1) return null;
            return c.Make(pos, "swf", len, true);
        }
        if (h[0] == 'C' && (h[8] & 0x0F) != 8 && h[8] != 0x78) return null;
        return c.Make(pos, "swf", len, false);
    }

    // ================================================================ MP3
    static readonly int[] Mp3BrV1L2 = { 0, 32, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384, 0 };
    static readonly int[] Mp3BrV1L3 = { 0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 0 };
    static readonly int[] Mp3BrV2 = { 0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160, 0 };
    static readonly int[][] Mp3Sr = { new[] { 44100, 48000, 32000 }, new[] { 22050, 24000, 16000 }, new[] { 11025, 12000, 8000 } };

    static bool Mp3Hdr(ReadOnlySpan<byte> s, out int flen, out int sig)
    {
        flen = 0; sig = 0;
        if (s.Length < 4 || s[0] != 0xFF || (s[1] & 0xE0) != 0xE0) return false;
        int vb = (s[1] >> 3) & 3, lb = (s[1] >> 1) & 3;
        if (vb == 1 || lb == 0 || lb == 3) return false;           // reserved version, reserved layer, layer I
        int layer = 4 - lb;
        int bi = s[2] >> 4, si = (s[2] >> 2) & 3, pad = (s[2] >> 1) & 1;
        if (bi == 0 || bi == 15 || si == 3 || (s[3] & 3) == 2) return false;
        bool v1 = vb == 3;
        int vidx = v1 ? 0 : vb == 2 ? 1 : 2;
        int br = (v1 ? (layer == 2 ? Mp3BrV1L2[bi] : Mp3BrV1L3[bi]) : Mp3BrV2[bi]) * 1000;
        int sr = Mp3Sr[vidx][si];
        flen = layer == 3 ? (v1 ? 144 : 72) * br / sr + pad : 144 * br / sr + pad;
        if (flen < 21) return false;
        sig = (vidx << 8) | (layer << 4) | si;
        return true;
    }

    static int Mp3Walk(Carver c, long start, long limit, out long end)
    {
        long off = start;
        int n = 0, sig0 = -1;
        while (off + 4 <= limit)
        {
            var s = c.W1.At(off, 4, 65536);
            if (s.Length < 4 || !Mp3Hdr(s, out int fl, out int sig) || (sig0 >= 0 && sig != sig0) || off + fl > limit) break;
            sig0 = sig;
            off += fl;
            n++;
        }
        end = off;
        return n;
    }

    static CarveHit? Mp3Finish(Carver c, long pos, long end)
    {
        var t = c.W1.At(end, 128, 4096);
        bool tag = t.Length >= 128 && Has(t, 0, "TAG"u8);
        return c.MakeStream(pos, "mp3", end - pos + (tag ? 128 : 0), tag);
    }

    static CarveHit? Mp3Sync(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if ((h[1] & 0xE0) != 0xE0 || pos < c.StreamEnd || !Mp3Hdr(h, out _, out _) || !c.Enabled("mp3")) return null;
        int n = Mp3Walk(c, pos, Math.Min(c.Len, pos + c.MaxOf("mp3")), out long end);
        return n >= 3 ? Mp3Finish(c, pos, end) : null;
    }

    static CarveHit? Id3Mp3(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 32 || h[1] != 'D' || h[2] != '3' || h[3] < 2 || h[3] > 4 || h[4] == 0xFF || (h[5] & 0x0F) != 0) return null;
        for (int i = 6; i < 10; i++) if (h[i] >= 0x80) return null;
        long tag = 10 + ((h[6] << 21) | (h[7] << 14) | (h[8] << 7) | h[9]);
        if ((h[5] & 0x10) != 0 && h[3] == 4) tag += 10;
        if (!c.Enabled("mp3") || pos + tag + 4 > c.Len) return null;
        int n = Mp3Walk(c, pos + tag, Math.Min(c.Len, pos + c.MaxOf("mp3")), out long end);
        return n >= 2 ? Mp3Finish(c, pos, end) : null;
    }

    // ================================================================ FLAC
    static bool FlacFrameAt(ReadOnlySpan<byte> s)
    {
        if (s.Length < 8 || s[0] != 0xFF || (s[1] & 0xFE) != 0xF8) return false;
        int bs = s[2] >> 4, sr = s[2] & 15, ch = s[3] >> 4, ss = (s[3] >> 1) & 7;
        if (bs == 0 || sr == 15 || ch > 10 || ss == 3 || ss == 7 || (s[3] & 1) != 0) return false;
        byte b = s[4];
        int extra = b < 0x80 ? 0 : (b & 0xE0) == 0xC0 ? 1 : (b & 0xF0) == 0xE0 ? 2 : (b & 0xF8) == 0xF0 ? 3 : (b & 0xFC) == 0xF8 ? 4 : (b & 0xFE) == 0xFC ? 5 : b == 0xFE ? 6 : -1;
        if (extra < 0) return false;
        int p = 5 + extra;
        if (bs == 6) p += 1; else if (bs == 7) p += 2;
        if (sr == 12) p += 1; else if (sr == 13 || sr == 14) p += 2;
        return p < s.Length && CarveCrc.Crc8(s[..p]) == s[p];
    }

    static CarveHit? Flac(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 64 || !Has(h, 0, "fLaC"u8) || (h[4] & 0x7F) != 0 || ((h[5] << 16) | (h[6] << 8) | h[7]) != 34) return null;
        int minBlock = B16(h, 8), maxBlock = B16(h, 10);
        int minFrame = (h[12] << 16) | (h[13] << 8) | h[14], maxFrame = (h[15] << 16) | (h[16] << 8) | h[17];
        if (minBlock < 16 || maxBlock < minBlock || !c.Enabled("flac")) return null;
        long limit = Math.Min(c.Len, pos + c.MaxOf("flac"));
        long off = pos + 4;
        bool lastBlock = false;
        for (int i = 0; i < 256 && !lastBlock; i++)
        {
            var s = c.W1.At(off, 4, 4096);
            if (s.Length < 4 || (s[0] & 0x7F) == 127) return null;
            lastBlock = (s[0] & 0x80) != 0;
            off += 4 + ((s[1] << 16) | (s[2] << 8) | s[3]);
        }
        if (!lastBlock || off + 16 > limit) return null;
        var f0 = c.W1.At(off, 24, 4096);
        if (!FlacFrameAt(f0)) return null;
        long last = off;
        int region = maxFrame > 0 ? Math.Min(maxFrame + 16, 512 * 1024 - 64) : 65536;
        int skip = Math.Max(minFrame, 10);
        while (last < limit)
        {
            long from = last + skip;
            if (from >= limit) break;
            var s = c.W1.At(from, region + 32, region + 32);
            if (s.Length < 8) break;
            int i = 0, found = -1;
            while (i < s.Length)
            {
                int k = s[i..].IndexOf((byte)0xFF);
                if (k < 0) break;
                i += k;
                if (i > region) break;
                if (FlacFrameAt(s[i..])) { found = i; break; }
                i++;
            }
            if (found < 0) break;
            last = from + found;
        }
        long tail = maxFrame > 0 ? maxFrame : 16384;
        return c.Make(pos, "flac", last + tail - pos, false);
    }

    // ================================================================ Ogg (ogg / opus / ogv)
    static CarveHit? Ogg(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 64 || !Has(h, 0, "OggS"u8) || h[4] != 0 || (h[5] & 0x02) == 0) return null;
        if (!c.Enabled("ogg") && !c.Enabled("opus") && !c.Enabled("ogv")) return null;
        long limit = Math.Min(c.Len, pos + c.MaxOf("ogg"));
        long off = pos;
        int bos = 0, eos = 0, pages = 0;
        bool video = false, opus = false, ended = false;
        for (int guard = 0; guard < 50_000_000 && off + 27 <= limit; guard++)
        {
            var s = c.W1.At(off, 27 + 255, 262144);
            if (s.Length < 27 || !Has(s, 0, "OggS"u8) || s[4] != 0) break;
            int nseg = s[26];
            if (s.Length < 27 + nseg) break;
            int body = 0;
            for (int i = 0; i < nseg; i++) body += s[27 + i];
            int plen = 27 + nseg + body;
            if (off + plen > limit) break;
            var pg = c.W1.At(off, plen, 262144);
            if (pg.Length < plen || CarveCrc.OggCrc(pg) != U32(pg, 22)) break;
            byte flags = pg[5];
            if ((flags & 2) != 0)
            {
                if (pages > bos) break;                           // new logical stream after data: chained file, stop
                bos++;
                var b = pg[(27 + nseg)..];
                if (Has(b, 0, OggTheora) || Has(b, 0, "fishead\0"u8) || Has(b, 0, "\x01video"u8) || Has(b, 0, OggKate)) video = true;
                else if (Has(b, 0, "OpusHead"u8)) opus = true;
            }
            if ((flags & 4) != 0) eos++;
            off += plen;
            pages++;
            if (bos > 0 && eos >= bos) { ended = true; break; }
        }
        if (pages == 0 || bos == 0) return null;
        string ext = video ? "ogv" : opus ? "opus" : "ogg";
        return c.Make(pos, ext, off - pos, ended);
    }

    // ================================================================ MIDI / AMR / APE
    static CarveHit? Midi(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 22 || !Has(h, 0, "MThd"u8) || B32(h, 4) != 6) return null;
        int fmt = B16(h, 8), tracks = B16(h, 10), div = B16(h, 12);
        if (fmt > 2 || tracks < 1 || tracks > 1024 || div == 0 || !c.Enabled("mid")) return null;
        long limit = Math.Min(c.Len, pos + c.MaxOf("mid"));
        long off = pos + 14;
        int got = 0;
        for (int i = 0; i < tracks && off + 8 <= limit; i++)
        {
            var s = c.W1.At(off, 8, 4096);
            if (s.Length < 8 || !Has(s, 0, "MTrk"u8)) break;
            uint len = B32(s, 4);
            if (len > limit - off - 8) break;
            off += 8 + len;
            got++;
        }
        if (got == 0) return null;
        return c.Make(pos, "mid", off - pos, got == tracks);
    }

    static readonly byte[] AmrNb = { 13, 14, 16, 18, 20, 21, 27, 32, 6, 0, 0, 0, 0, 0, 0, 1 };
    static readonly byte[] AmrWb = { 18, 24, 33, 37, 41, 47, 51, 59, 61, 6, 0, 0, 0, 0, 1, 1 };

    static CarveHit? Amr(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        int start; byte[] tab;
        if (Has(h, 0, "#!AMR\n"u8)) { start = 6; tab = AmrNb; }
        else if (Has(h, 0, "#!AMR-WB\n"u8)) { start = 9; tab = AmrWb; }
        else return null;
        if (!c.Enabled("amr")) return null;
        long limit = Math.Min(c.Len, pos + c.MaxOf("amr"));
        long off = pos + start;
        int frames = 0;
        while (off < limit)
        {
            var s = c.W1.At(off, 1, 65536);
            if (s.Length < 1 || (s[0] & 0x83) != 0) break;
            int sz = tab[(s[0] >> 3) & 15];
            if (sz == 0 || off + sz > limit) break;
            off += sz;
            frames++;
        }
        if (frames < 10) return null;
        return c.Make(pos, "amr", off - pos, false);
    }

    static CarveHit? Ape(Carver c, long pos, ReadOnlySpan<byte> h)
    {
        if (h.Length < 76 || !Has(h, 0, "MAC "u8)) return null;
        int ver = U16(h, 4);
        if (ver < 3980 || ver > 4200) return null;
        uint desc = U32(h, 8), hd = U32(h, 12), seek = U32(h, 16), wavHd = U32(h, 20), tail = U32(h, 32);
        ulong data = ((ulong)U32(h, 28) << 32) | U32(h, 24);
        if (desc < 52 || desc > 4096 || hd < 24 || hd > 4096 || data == 0 || data > (ulong)c.MaxOf("ape")) return null;
        return c.Make(pos, "ape", (long)((ulong)desc + hd + seek + wavHd + data + tail), true);
    }
}
