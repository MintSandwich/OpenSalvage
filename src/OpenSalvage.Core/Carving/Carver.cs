// M4 - signature based file carving. Public API: Carver, CarveHit, CarveTypeInfo (see docs/SPEC.md).
// Everything else in this folder is internal and prefixed with "Carve".
using System.Buffers.Binary;

namespace OpenSalvage.Core.Carving;

/// <summary>A file recognised at a device position. Size is capped to the type maximum and to the device end.</summary>
public sealed record CarveHit(string Extension, string Description, FileCategory Category, long Size, bool SizeIsExact, DateTime? TimestampUtc = null);

public sealed record CarveTypeInfo(string Extension, string Description, FileCategory Category);

internal delegate CarveHit? CarveHandler(Carver c, long pos, ReadOnlySpan<byte> head);

internal sealed record CarveTypeDef(string Ext, string Desc, FileCategory Cat, long Max);

/// <summary>Extra cheap pre-filters on fixed offsets other than byte 0.</summary>
internal enum CarveGate { Bmff4, M2ts4, Mobi60, Tar257, Iso510 }

/// <summary>Registry: adding a type is one T(...) entry plus a handler registered with S(...) / G(...).</summary>
internal sealed class CarveReg
{
    public readonly List<CarveTypeDef> Types = new();
    public readonly List<(int First, string[] Exts, CarveHandler H)> Sigs = new();
    public readonly List<(CarveGate Gate, string[] Exts, CarveHandler H)> Gates = new();

    public void T(string ext, string desc, FileCategory cat, long max) => Types.Add(new CarveTypeDef(ext, desc, cat, max));

    /// <summary>Registers handler h for every listed first byte; exts = space separated extensions it may produce.</summary>
    public void S(string exts, CarveHandler h, params int[] firsts)
    {
        var e = exts.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (var f in firsts) Sigs.Add((f, e, h));
    }

    public void G(CarveGate g, string exts, CarveHandler h) => Gates.Add((g, exts.Split(' ', StringSplitOptions.RemoveEmptyEntries), h));
}

/// <summary>
/// Signature carver. TryCarve(devicePos, head) returns a hit only when a supported file STARTS exactly at devicePos.
/// One instance is used from one thread only (it owns reusable read buffers).
/// </summary>
public sealed class Carver
{
    internal const int BigSize = 1 << 20;

    static readonly CarveReg Reg = BuildReg();
    static readonly Dictionary<string, CarveTypeDef> Defs = BuildDefs();

    /// <summary>One entry per extension that can be produced (for the UI type picker).</summary>
    public static IReadOnlyList<CarveTypeInfo> SupportedTypes { get; } = BuildInfos();

    static CarveReg BuildReg()
    {
        var r = new CarveReg();
        CarveSignatures.RegisterImages(r);
        CarveSignatures.RegisterMedia(r);
        CarveSignatures.RegisterDocuments(r);
        CarveSignatures.RegisterArchives(r);
        CarveSignatures.RegisterMisc(r);
        return r;
    }

    static Dictionary<string, CarveTypeDef> BuildDefs()
    {
        var d = new Dictionary<string, CarveTypeDef>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in Reg.Types) d[t.Ext] = t;
        return d;
    }

    static IReadOnlyList<CarveTypeInfo> BuildInfos()
    {
        var l = new List<CarveTypeInfo>(Reg.Types.Count);
        foreach (var t in Reg.Types) l.Add(new CarveTypeInfo(t.Ext, t.Desc, t.Cat));
        return l;
    }

    // ---------------------------------------------------------------- instance state
    internal readonly IDiskReader Disk;
    internal readonly long Len;
    readonly HashSet<string>? _enabled;
    readonly CarveHandler[]?[] _table = new CarveHandler[256][];
    readonly CarveHandler? _gBmff, _gM2ts, _gMobi, _gTar, _gIso;

    internal readonly CarveWin W1, W2;
    internal readonly byte[] Big = new byte[BigSize];
    internal readonly byte[] Tmp = new byte[65536];
    ulong[]? _arrA, _arrB;
    long _lastPos = -1;

    /// <summary>End of the last self-similar stream/text hit (ts, mpg, mp3, eml, html, xml): such formats repeat their own
    /// signature inside the file, so positions before this are not re-examined (avoids quadratic rescans).</summary>
    internal long StreamEnd;

    /// <summary>Negative cache: an svg/html end-marker search that found nothing up to this offset.</summary>
    internal long SvgFailEnd, HtmlFailEnd;
    internal ulong[] ArrA => _arrA ??= new ulong[16384];
    internal ulong[] ArrB => _arrB ??= new ulong[16384];

    public Carver(IDiskReader disk, IReadOnlySet<string>? enabledExtensions = null)
    {
        ArgumentNullException.ThrowIfNull(disk);
        Disk = disk;
        Len = Math.Max(0, disk.Length);
        if (enabledExtensions != null)
        {
            _enabled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in enabledExtensions) _enabled.Add(e.TrimStart('.'));
        }
        W1 = new CarveWin(disk, Len, 512 * 1024);
        W2 = new CarveWin(disk, Len, 512 * 1024);

        var lists = new List<CarveHandler>?[256];
        foreach (var (first, exts, h) in Reg.Sigs)
        {
            if (first < 0 || first > 255 || !AnyEnabled(exts)) continue;
            (lists[first] ??= new List<CarveHandler>()).Add(h);
        }
        for (int i = 0; i < 256; i++) if (lists[i] != null) _table[i] = lists[i]!.ToArray();
        foreach (var (gate, exts, h) in Reg.Gates)
        {
            if (!AnyEnabled(exts)) continue;
            switch (gate)
            {
                case CarveGate.Bmff4: _gBmff = h; break;
                case CarveGate.M2ts4: _gM2ts = h; break;
                case CarveGate.Mobi60: _gMobi = h; break;
                case CarveGate.Tar257: _gTar = h; break;
                case CarveGate.Iso510: _gIso = h; break;
            }
        }
    }

    bool AnyEnabled(string[] exts)
    {
        if (_enabled == null) return true;
        foreach (var e in exts) if (_enabled.Contains(e)) return true;
        return false;
    }

    internal bool Enabled(string ext) => _enabled == null || _enabled.Contains(ext);

    internal long MaxOf(string ext) => Defs.TryGetValue(ext, out var d) ? d.Max : 0;

    /// <summary>Builds a hit; size is clamped to the type maximum and to the device end (clamping clears SizeIsExact).</summary>
    internal CarveHit? Make(long pos, string ext, long size, bool exact, DateTime? ts = null)
    {
        if (size <= 0 || !Defs.TryGetValue(ext, out var d)) return null;
        if (_enabled != null && !_enabled.Contains(ext)) return null;
        if (size > d.Max) { size = d.Max; exact = false; }
        long avail = Len - pos;
        if (size > avail) { size = avail; exact = false; }
        if (size <= 0) return null;
        return new CarveHit(d.Ext, d.Desc, d.Cat, size, exact, ts);
    }

    // ---------------------------------------------------------------- hot path
    /// <summary>Returns a hit if a supported file starts exactly at devicePos. head = bytes at devicePos (>= min(4096, to end)).</summary>
    public CarveHit? TryCarve(long devicePos, ReadOnlySpan<byte> head)
    {
        if (head.Length < 32 || devicePos < 0) return null;
        if (devicePos < _lastPos) { StreamEnd = 0; SvgFailEnd = 0; HtmlFailEnd = 0; }
        _lastPos = devicePos;
        try
        {
            var list = _table[head[0]];
            if (list != null)
            {
                for (int i = 0; i < list.Length; i++)
                {
                    var r = list[i](this, devicePos, head);
                    if (r != null) return r;
                }
            }
            byte b4 = head[4];
            if (b4 == (byte)'m' && head[0] != 0 && _gBmff != null)
            {
                var r = _gBmff(this, devicePos, head);
                if (r != null) return r;
            }
            if (b4 == 0x47 && _gM2ts != null)
            {
                var r = _gM2ts(this, devicePos, head);
                if (r != null) return r;
            }
            if (head.Length > 261 && head[257] == (byte)'u' && _gTar != null)
            {
                var r = _gTar(this, devicePos, head);
                if (r != null) return r;
            }
            if (head.Length > 70 && head[60] == (byte)'B' && _gMobi != null)
            {
                var r = _gMobi(this, devicePos, head);
                if (r != null) return r;
            }
            if (head.Length >= 512 && head[510] == 0x55 && head[511] == 0xAA && _gIso != null)
                return _gIso(this, devicePos, head);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not DeviceLostException)
        {
            // corrupt structure we did not anticipate: treat as "not a file here"
            return null;
        }
    }

    /// <summary>Make() for self-similar stream/text formats: also remembers the hit range in StreamEnd.</summary>
    internal CarveHit? MakeStream(long pos, string ext, long size, bool exact, DateTime? ts = null)
    {
        var h = Make(pos, ext, size, exact, ts);
        if (h != null) StreamEnd = pos + h.Size;
        return h;
    }

    // ---------------------------------------------------------------- shared scanning helpers
    /// <summary>Reads up to max bytes at off into the shared 1 MiB buffer (valid until the next Block call).</summary>
    internal ReadOnlySpan<byte> Block(long off, int max = BigSize)
    {
        if (off < 0 || off >= Len) return default;
        int n = (int)Math.Min(Math.Min(max, BigSize), Len - off);
        if (n <= 0) return default;
        int got = Disk.Read(off, Big.AsSpan(0, n));
        return new ReadOnlySpan<byte>(Big, 0, Math.Max(0, got));
    }

    /// <summary>First occurrence of pat in [from, limit), or -1. Reads in 1 MiB blocks.</summary>
    internal long IndexOf(long from, long limit, ReadOnlySpan<byte> pat)
    {
        limit = Math.Min(limit, Len);
        long p = from;
        while (p + pat.Length <= limit)
        {
            int want = (int)Math.Min(BigSize, limit - p);
            var blk = Block(p, want);
            if (blk.Length < pat.Length) return -1;
            int i = blk.IndexOf(pat);
            if (i >= 0) return p + i;
            if (blk.Length < want) return -1;
            p += blk.Length - (pat.Length - 1);
        }
        return -1;
    }

    /// <summary>Position just after the first occurrence of marker within maxLen bytes of from; -1 if absent.
    /// stopAtNul: give up at the first NUL byte (text formats).</summary>
    internal long MarkerEnd(long from, ReadOnlySpan<byte> marker, long maxLen, bool ignoreCase, bool stopAtNul) =>
        MarkerEnd(from, marker, maxLen, ignoreCase, stopAtNul, out _);

    /// <summary>As above; stoppedAt = offset up to which the search ran without a match (NUL, limit or end of device).</summary>
    internal long MarkerEnd(long from, ReadOnlySpan<byte> marker, long maxLen, bool ignoreCase, bool stopAtNul, out long stoppedAt)
    {
        stoppedAt = from;
        long limit = Math.Min(Len, from + maxLen);
        long p = from;
        byte lo = marker[0], up = lo;
        if (ignoreCase && lo >= (byte)'a' && lo <= (byte)'z') up = (byte)(lo - 32);
        while (p + marker.Length <= limit)
        {
            int want = (int)Math.Min(BigSize, limit - p);
            var blk = Block(p, want);
            if (blk.Length < marker.Length) { stoppedAt = p + blk.Length; return -1; }
            var search = blk;
            int nul = -1;
            if (stopAtNul) { nul = blk.IndexOf((byte)0); if (nul >= 0) search = blk[..nul]; }
            int i;
            if (!ignoreCase) i = search.IndexOf(marker);
            else i = CarveU.IndexOfIgnoreCase(search, marker, lo, up);
            if (i >= 0) return p + i + marker.Length;
            if (nul >= 0) { stoppedAt = p + nul; return -1; }
            if (blk.Length < want) { stoppedAt = p + blk.Length; return -1; }
            p += blk.Length - (marker.Length - 1);
            stoppedAt = p;
        }
        stoppedAt = limit;
        return -1;
    }

    /// <summary>End of the text run starting at pos: first 512-byte sector with a NUL byte (cut at the NUL) or more than
    /// 5% control bytes. Result is an absolute offset, at most pos + maxLen.</summary>
    internal long TextEnd(long pos, long maxLen)
    {
        long limit = Math.Min(Len, pos + maxLen);
        long p = pos;
        while (p < limit)
        {
            var blk = Block(p, (int)Math.Min(BigSize, limit - p));
            if (blk.Length == 0) break;
            for (int s = 0; s < blk.Length; s += 512)
            {
                var sec = blk.Slice(s, Math.Min(512, blk.Length - s));
                int nul = sec.IndexOf((byte)0);
                if (nul >= 0) return p + s + nul;
                int bad = 0;
                for (int i = 0; i < sec.Length; i++)
                {
                    byte b = sec[i];
                    if (b < 9 || (b > 13 && b < 32 && b != 27) || b == 0x7F || b == 0xC0 || b == 0xC1 || b >= 0xF5) bad++;
                }
                if (bad * 20 > sec.Length) return p + s;
            }
            p += blk.Length;
            if (blk.Length < 512) break;
        }
        return Math.Min(p, limit);
    }

    /// <summary>Fills dest with count values of the given TIFF type size starting at absolute offset; false on short read.</summary>
    internal bool ReadUInts(long off, int elemSize, int count, bool le, ulong[] dest)
    {
        if (count <= 0 || count > dest.Length) return false;
        var s = W2.At(off, count * elemSize, count * elemSize);
        if (s.Length < count * elemSize) return false;
        for (int i = 0; i < count; i++)
        {
            int o = i * elemSize;
            dest[i] = elemSize switch
            {
                1 => s[o],
                2 => CarveU.R16(s, o, le),
                4 => CarveU.R32(s, o, le),
                _ => le ? BinaryPrimitives.ReadUInt64LittleEndian(s[o..]) : BinaryPrimitives.ReadUInt64BigEndian(s[o..]),
            };
        }
        return true;
    }
}

/// <summary>Small read window over the device: spans stay valid only until the next At() call on the same window.</summary>
internal sealed class CarveWin
{
    readonly IDiskReader _d;
    readonly long _len;
    readonly byte[] _buf;
    long _start = -1;
    int _n;

    public CarveWin(IDiskReader d, long len, int cap) { _d = d; _len = len; _buf = new byte[cap]; }

    /// <summary>Returns up to len bytes at off (fewer at the device end or when len exceeds the window capacity).
    /// fetch = how much to read when the window has to be refilled.</summary>
    public ReadOnlySpan<byte> At(long off, int len, int fetch = 16384)
    {
        if (off < 0 || off >= _len || len <= 0) return default;
        long avail = _len - off;
        if (len > _buf.Length) len = _buf.Length;
        if (len > avail) len = (int)avail;
        if (_start >= 0 && off >= _start && off + len <= _start + _n)
            return new ReadOnlySpan<byte>(_buf, (int)(off - _start), len);
        int want = Math.Clamp(fetch, len, _buf.Length);
        if (want > avail) want = (int)avail;
        int got = _d.Read(off, _buf.AsSpan(0, want));
        if (got < 0) got = 0;
        _start = off; _n = got;
        return new ReadOnlySpan<byte>(_buf, 0, Math.Min(len, got));
    }
}

/// <summary>Byte parsing helpers (explicit endianness) shared by all signature families.</summary>
internal static class CarveU
{
    public const long KiB = 1024, MiB = 1024 * 1024, GiB = 1024L * 1024 * 1024;

    public static readonly byte[] PngSig = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
    public static readonly byte[] Jp2Sig = { 0, 0, 0, 0x0C, 0x6A, 0x50, 0x20, 0x20, 0x0D, 0x0A, 0x87, 0x0A };
    public static readonly byte[] WmfMagic = { 0xD7, 0xCD, 0xC6, 0x9A };
    public static readonly byte[] EbmlMagic = { 0x1A, 0x45, 0xDF, 0xA3 };
    public static readonly byte[] MkvSegment = { 0x18, 0x53, 0x80, 0x67 };
    public static readonly byte[] OggTheora = { 0x80, (byte)'t', (byte)'h', (byte)'e', (byte)'o', (byte)'r', (byte)'a' };
    public static readonly byte[] OggKate = { 0x80, (byte)'k', (byte)'a', (byte)'t', (byte)'e' };
    public static readonly byte[] MobiEof = { 0xE9, 0x8E, 0x0D, 0x0A };
    public static readonly byte[] DosEpsMagic = { 0xC5, 0xD0, 0xD3, 0xC6 };
    public static readonly byte[] ZstdMagic = { 0x28, 0xB5, 0x2F, 0xFD };
    public static readonly byte[] XzMagic = { 0xFD, 0x37, 0x7A, 0x58, 0x5A, 0 };
    public static readonly byte[] SevenZMagic = { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C };
    public static readonly byte[] Bz2Block = { 0x31, 0x41, 0x59, 0x26, 0x53, 0x59 };

    public static ushort U16(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadUInt16LittleEndian(s[o..]);
    public static uint U32(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadUInt32LittleEndian(s[o..]);
    public static ulong U64(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadUInt64LittleEndian(s[o..]);
    public static ushort B16(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadUInt16BigEndian(s[o..]);
    public static uint B32(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadUInt32BigEndian(s[o..]);
    public static ulong B64(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadUInt64BigEndian(s[o..]);
    public static ushort R16(ReadOnlySpan<byte> s, int o, bool le) => le ? U16(s, o) : B16(s, o);
    public static uint R32(ReadOnlySpan<byte> s, int o, bool le) => le ? U32(s, o) : B32(s, o);

    public static bool Has(ReadOnlySpan<byte> s, int o, ReadOnlySpan<byte> pat) =>
        o >= 0 && s.Length >= o + pat.Length && s.Slice(o, pat.Length).SequenceEqual(pat);

    public static bool IsPrintable4(ReadOnlySpan<byte> s, int o)
    {
        if (s.Length < o + 4) return false;
        for (int i = 0; i < 4; i++) if (s[o + i] < 0x20 || s[o + i] > 0x7E) return false;
        return true;
    }

    public static bool IsAlpha4(ReadOnlySpan<byte> s, int o)
    {
        if (s.Length < o + 4) return false;
        for (int i = 0; i < 4; i++)
        {
            byte b = s[o + i];
            if (!((b >= 'A' && b <= 'Z') || (b >= 'a' && b <= 'z'))) return false;
        }
        return true;
    }

    public static int IndexOfIgnoreCase(ReadOnlySpan<byte> hay, ReadOnlySpan<byte> pat, byte lo, byte up)
    {
        int from = 0;
        while (from <= hay.Length - pat.Length)
        {
            int i = lo == up ? hay[from..].IndexOf(lo) : hay[from..].IndexOfAny(lo, up);
            if (i < 0) return -1;
            i += from;
            if (i + pat.Length > hay.Length) return -1;
            bool ok = true;
            for (int k = 1; k < pat.Length; k++)
            {
                byte a = hay[i + k], b = pat[k];
                if (a >= 'A' && a <= 'Z') a += 32;
                if (b >= 'A' && b <= 'Z') b += 32;
                if (a != b) { ok = false; break; }
            }
            if (ok) return i;
            from = i + 1;
        }
        return -1;
    }

    /// <summary>Case-insensitive ASCII prefix test.</summary>
    public static bool StartsWithIC(ReadOnlySpan<byte> s, ReadOnlySpan<byte> lowerPat)
    {
        if (s.Length < lowerPat.Length) return false;
        for (int i = 0; i < lowerPat.Length; i++)
        {
            byte a = s[i];
            if (a >= 'A' && a <= 'Z') a += 32;
            if (a != lowerPat[i]) return false;
        }
        return true;
    }

    /// <summary>Seconds since 1970 to a UTC DateTime when plausible (1990 .. now + 1 year).</summary>
    public static DateTime? FromUnix(long secs)
    {
        if (secs < 631152000L || secs > DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 31536000L) return null;
        return DateTime.UnixEpoch.AddSeconds(secs);
    }

    public static DateTime? FromFileTime(ulong ft)
    {
        long t = TimeUtil.FromFileTime(unchecked((long)ft));
        return t > 0 && t >= new DateTime(1990, 1, 1).Ticks ? new DateTime(t, DateTimeKind.Utc) : null;
    }

    /// <summary>EBML-like variable length integer (used by Matroska and RAR5 helpers live elsewhere).</summary>
    public static bool IsAsciiText(ReadOnlySpan<byte> s)
    {
        foreach (var b in s) if (b < 0x20 || b > 0x7E) return false;
        return true;
    }
}

/// <summary>CRC helpers (zlib CRC-32, FLAC CRC-8, Ogg CRC-32, RAR3 CRC-16 = low half of CRC-32).</summary>
internal static class CarveCrc
{
    static readonly uint[] T32 = MakeTable(0xEDB88320u);
    static readonly uint[] TOgg = MakeOgg();
    static readonly byte[] T8 = MakeCrc8();

    static uint[] MakeTable(uint poly)
    {
        var t = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? (c >> 1) ^ poly : c >> 1;
            t[i] = c;
        }
        return t;
    }

    static uint[] MakeOgg()
    {
        var t = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i << 24;
            for (int k = 0; k < 8; k++) c = (c & 0x80000000u) != 0 ? (c << 1) ^ 0x04C11DB7u : c << 1;
            t[i] = c;
        }
        return t;
    }

    static byte[] MakeCrc8()
    {
        var t = new byte[256];
        for (int i = 0; i < 256; i++)
        {
            int c = i;
            for (int k = 0; k < 8; k++) c = (c & 0x80) != 0 ? ((c << 1) ^ 0x07) & 0xFF : (c << 1) & 0xFF;
            t[i] = (byte)c;
        }
        return t;
    }

    public static uint Crc32(ReadOnlySpan<byte> d, uint seed = 0)
    {
        uint c = ~seed;
        foreach (byte b in d) c = T32[(byte)c ^ b] ^ (c >> 8);
        return ~c;
    }

    public static byte Crc8(ReadOnlySpan<byte> d)
    {
        byte c = 0;
        foreach (byte b in d) c = T8[c ^ b];
        return c;
    }

    /// <summary>Ogg page CRC with the 4 checksum bytes (offset 22) treated as zero.</summary>
    public static uint OggCrc(ReadOnlySpan<byte> page)
    {
        uint c = 0;
        for (int i = 0; i < page.Length; i++)
        {
            byte b = (i >= 22 && i < 26) ? (byte)0 : page[i];
            c = (c << 8) ^ TOgg[(byte)(c >> 24) ^ b];
        }
        return c;
    }
}
