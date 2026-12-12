// Read-only positional reader for physical disks, volumes and disk image files.
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace OpenSalvage.Core.IO;

public sealed unsafe class DiskReader : IDiskReader
{
    const int CacheBlockSize = 64 * 1024;
    const int CacheBlockCount = 256;
    const int MaxChunk = 4 * 1024 * 1024;
    const int RetryPiece = 64 * 1024;
    const int MaxBadRanges = 10_000;
    const int GiveUpSectors = 2048;
    const int ProbeAfter = 16;           // consecutive bad sectors before checking that the device is still there

    readonly SafeFileHandle _handle;
    readonly int _sector;                // retry granularity and (devices) alignment
    int _disposed;
    long _badSectors;

    // sorted, disjoint [Start, End) ranges
    readonly object _badLock = new();
    readonly List<(long Start, long End)> _bad = new();

    // LRU cache of 64 KiB aligned blocks
    sealed class CacheEntry { public long Key; public byte[] Data = Array.Empty<byte>(); }
    readonly object _cacheLock = new();
    readonly Dictionary<long, LinkedListNode<CacheEntry>> _cacheMap = new();
    readonly LinkedList<CacheEntry> _cacheList = new();

    sealed class ReqState { public int Consecutive; public bool GiveUp; }

    public string Path { get; }
    public long Length { get; }
    public int SectorSize { get; }
    public bool IsDevice { get; }
    public long BadSectorCount => Interlocked.Read(ref _badSectors);

    public IReadOnlyList<(long Offset, long Length)> BadRanges
    {
        get
        {
            lock (_badLock)
            {
                var r = new List<(long, long)>(_bad.Count);
                foreach (var b in _bad) r.Add((b.Start, b.End - b.Start));
                return r;
            }
        }
    }

    DiskReader(string path, SafeFileHandle handle, long length, int sectorSize, bool isDevice)
    {
        Path = path; _handle = handle; Length = length; SectorSize = sectorSize; IsDevice = isDevice;
        _sector = sectorSize;
    }

    // ------------------------------------------------------------------ open

    public static DiskReader Open(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Path is empty.", nameof(path));
        return path.StartsWith(@"\\.\", StringComparison.Ordinal) ? OpenDevice(path) : OpenImage(path);
    }

    static DiskReader OpenDevice(string path)
    {
        var h = IoNative.CreateFile(path, IoNative.GenericRead, IoNative.FileShareRead | IoNative.FileShareWrite,
            IntPtr.Zero, IoNative.OpenExisting, 0, IntPtr.Zero);
        if (h.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            h.Dispose();
            if (err == IoNative.ErrorAccessDenied)
                throw new UnauthorizedAccessException($"Administrator rights are required to read {path}. Run OpenSalvage as administrator.");
            if (err == 2 || err == 3) throw new FileNotFoundException($"Device {path} was not found.", path);
            throw new IOException($"Cannot open {path}: {IoNative.Win32Message(err)}");
        }
        try
        {
            bool isVolume = path.Length >= 6 && path[5] == ':' || path.Length > 4 && path.AsSpan(4).StartsWith("Volume{", StringComparison.OrdinalIgnoreCase);
            if (isVolume)
            {
                // Allow reading past the end of the file system (ignore failure).
                IoNative.Ioctl(h, IoNative.FsctlAllowExtendedDasdIo, default, default, out _);
            }
            long length = 0; int bps = 0;
            if (!IoNative.TryGetLength(h, out length))
            {
                if (IoNative.TryGetGeometry(h, out long gsize, out int gbps)) { length = gsize; bps = gbps; }
            }
            if (bps == 0 && IoNative.TryGetGeometry(h, out _, out int b2)) bps = b2;
            if (bps == 0) bps = 512;
            if (length <= 0) throw new IOException($"Cannot determine the size of {path}.");
            return new DiskReader(path, h, length, bps, true);
        }
        catch
        {
            h.Dispose();
            throw;
        }
    }

    static DiskReader OpenImage(string path)
    {
        var h = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        try
        {
            long len = GetImageLength(h);
            return new DiskReader(path, h, len, 512, false);
        }
        catch
        {
            h.Dispose();
            throw;
        }
    }

    /// <summary>Length of the usable image data; throws NotSupportedException for dynamic VHD / VHDX.</summary>
    internal static long GetImageLength(SafeFileHandle h)
    {
        long fileLen = RandomAccess.GetLength(h);
        Span<byte> buf = stackalloc byte[512];
        if (fileLen >= 8)
        {
            int n = RandomAccess.Read(h, buf[..8], 0);
            if (n == 8)
            {
                var head = buf[..8];
                if (head.SequenceEqual("conectix"u8) || head.SequenceEqual("vhdxfile"u8))
                    throw new NotSupportedException("Dynamic VHD/VHDX images are not supported. Convert them to a fixed VHD or raw image first.");
            }
        }
        if (fileLen >= 1024)
        {
            int n = RandomAccess.Read(h, buf, fileLen - 512);
            if (n == 512 && buf[..8].SequenceEqual("conectix"u8))
            {
                uint diskType = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(buf[60..]);
                if (diskType == 3 || diskType == 4)
                    throw new NotSupportedException("Dynamic VHD/VHDX images are not supported. Convert them to a fixed VHD or raw image first.");
                return fileLen - 512;
            }
        }
        return fileLen;
    }

    // ------------------------------------------------------------------ read

    public int Read(long offset, Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        if (buffer.Length == 0 || offset >= Length) return 0;
        int want = (int)Math.Min((long)buffer.Length, Length - offset);
        var dst = buffer[..want];
        if (want <= CacheBlockSize) ReadCached(offset, dst);
        else ReadUncached(offset, dst);
        return want;
    }

    void ReadCached(long offset, Span<byte> dst)
    {
        long pos = offset;
        int copied = 0;
        while (copied < dst.Length)
        {
            long blockIndex = pos / CacheBlockSize;
            int inBlock = (int)(pos - blockIndex * CacheBlockSize);
            byte[] blk = GetBlock(blockIndex);
            int n = Math.Min(dst.Length - copied, blk.Length - inBlock);
            if (n <= 0) { dst[copied..].Clear(); return; }
            blk.AsSpan(inBlock, n).CopyTo(dst[copied..]);
            copied += n; pos += n;
        }
    }

    byte[] GetBlock(long index)
    {
        lock (_cacheLock)
        {
            if (_cacheMap.TryGetValue(index, out var node))
            {
                _cacheList.Remove(node);
                _cacheList.AddFirst(node);
                return node.Value.Data;
            }
        }
        long start = index * CacheBlockSize;
        int len = (int)Math.Min(CacheBlockSize, Length - start);
        var data = new byte[Math.Max(len, 0)];
        if (len > 0) ReadUncached(start, data);
        lock (_cacheLock)
        {
            if (_cacheMap.TryGetValue(index, out var existing)) return existing.Value.Data;
            var node = new LinkedListNode<CacheEntry>(new CacheEntry { Key = index, Data = data });
            _cacheList.AddFirst(node);
            _cacheMap[index] = node;
            while (_cacheList.Count > CacheBlockCount)
            {
                var last = _cacheList.Last!;
                _cacheList.RemoveLast();
                _cacheMap.Remove(last.Value.Key);
            }
        }
        return data;
    }

    void ReadUncached(long offset, Span<byte> dst)
    {
        var st = new ReqState();
        long end = offset + dst.Length;
        if (!IsDevice)
        {
            fixed (byte* d = dst)
            {
                for (long p = offset; p < end;)
                {
                    int n = (int)Math.Min(MaxChunk, end - p);
                    ReadChunk(p, d + (p - offset), n, st);
                    p += n;
                }
            }
            return;
        }

        int ss = _sector;
        long aStart = offset - offset % ss;
        long aEnd = Math.Min(Length, (end + ss - 1) / ss * ss);
        if (aEnd <= aStart) { dst.Clear(); return; }
        byte* bounce = (byte*)NativeMemory.AlignedAlloc((nuint)Math.Min(aEnd - aStart, MaxChunk), 4096);
        try
        {
            for (long p = aStart; p < aEnd;)
            {
                int n = (int)Math.Min(MaxChunk, aEnd - p);
                ReadChunk(p, bounce, n, st);
                long s = Math.Max(p, offset), e = Math.Min(p + n, end);
                if (e > s)
                    new ReadOnlySpan<byte>(bounce + (s - p), (int)(e - s)).CopyTo(dst.Slice((int)(s - offset), (int)(e - s)));
                p += n;
            }
        }
        finally { NativeMemory.AlignedFree(bounce); }
    }

    /// <summary>Reads exactly len bytes (zero-filling anything unreadable). off/len are sector aligned for devices.</summary>
    void ReadChunk(long off, byte* buf, int len, ReqState st)
    {
        if (st.GiveUp) { new Span<byte>(buf, len).Clear(); AddBad(off, len); return; }
        int err = TryRead(off, buf, len, out int got);
        if (err == 0)
        {
            if (got < len) new Span<byte>(buf + got, len - got).Clear();
            return;
        }
        Classify(err);
        // media error: retry in 64 KiB pieces, then sector by sector
        int ss = _sector;
        for (int po = 0; po < len; po += RetryPiece)
        {
            int pn = Math.Min(RetryPiece, len - po);
            if (st.GiveUp) { new Span<byte>(buf + po, len - po).Clear(); AddBad(off + po, len - po); return; }
            int e = TryRead(off + po, buf + po, pn, out got);
            if (e == 0)
            {
                if (got < pn) new Span<byte>(buf + po + got, pn - got).Clear();
                st.Consecutive = 0;
                continue;
            }
            Classify(e);
            for (int so = 0; so < pn; so += ss)
            {
                if (st.GiveUp) { new Span<byte>(buf + po + so, pn - so).Clear(); AddBad(off + po + so, pn - so); break; }
                int sn = Math.Min(ss, pn - so);
                e = TryRead(off + po + so, buf + po + so, sn, out got);
                if (e == 0)
                {
                    if (got < sn) new Span<byte>(buf + po + so + got, sn - got).Clear();
                    st.Consecutive = 0;
                }
                else
                {
                    Classify(e);
                    new Span<byte>(buf + po + so, sn).Clear();
                    AddBad(off + po + so, sn);
                    ++st.Consecutive;
                    if (st.Consecutive == ProbeAfter && IsDevice) EnsureDeviceAlive();
                    if (st.Consecutive > GiveUpSectors) st.GiveUp = true;
                }
            }
        }
    }

    /// <summary>Returns 0 on success (got = bytes read, fewer only at EOF) or the Win32 error.</summary>
    int TryRead(long off, byte* p, int len, out int got)
    {
        got = 0;
        while (got < len)
        {
            long o = off + got;
            var ov = new NativeOverlapped { OffsetLow = (int)(o & 0xFFFFFFFF), OffsetHigh = (int)(o >> 32) };
            if (IoNative.ReadFile(_handle, p + got, (uint)(len - got), out uint r, &ov))
            {
                if (r == 0) break;
                got += (int)r;
            }
            else
            {
                int err = Marshal.GetLastWin32Error();
                if (err == 38) { got += (int)r; break; } // ERROR_HANDLE_EOF
                return err;
            }
        }
        return 0;
    }

    /// <summary>A pulled USB device can report I/O-device errors for every sector; don't mistake that for a bad disk.</summary>
    void EnsureDeviceAlive()
    {
        Span<byte> o = stackalloc byte[8];
        bool ok = IoNative.Ioctl(_handle, IoNative.IoctlDiskGetLengthInfo, default, o, out int r) && r >= 8;
        if (ok) return;
        int err = Marshal.GetLastWin32Error();
        throw new DeviceLostException($"The device {Path} is no longer available: {IoNative.Win32Message(err)}");
    }

    static bool IsMediaError(int e) => e is 23 or 27 or 30 or 31 or 1117 or 121 or 483;
    static bool IsDeviceLost(int e) => e is 21 or 1167 or 433 or 55 or 2 or 3 or 6;

    /// <summary>Throws for device-lost and unexpected errors; returns normally for media errors.</summary>
    void Classify(int err)
    {
        if (IsMediaError(err)) return;
        if (IsDeviceLost(err))
            throw new DeviceLostException($"The device {Path} is no longer available: {IoNative.Win32Message(err)}");
        throw new IOException($"Read error on {Path}: {IoNative.Win32Message(err)} (code {err})");
    }

    void AddBad(long offset, long length)
    {
        if (length <= 0) return;
        lock (_badLock)
        {
            long s = offset, e = offset + length;
            int lo = 0, hi = _bad.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (_bad[mid].End < s) lo = mid + 1; else hi = mid;
            }
            int i = lo, j = i;
            long covered = 0, ns = s, ne = e;
            while (j < _bad.Count && _bad[j].Start <= e)
            {
                var r = _bad[j];
                long ov = Math.Min(r.End, e) - Math.Max(r.Start, s);
                if (ov > 0) covered += ov;
                ns = Math.Min(ns, r.Start); ne = Math.Max(ne, r.End);
                j++;
            }
            long fresh = length - covered;
            if (fresh <= 0) return;
            Interlocked.Add(ref _badSectors, (fresh + _sector - 1) / _sector);
            if (j == i && _bad.Count >= MaxBadRanges) return;
            _bad.RemoveRange(i, j - i);
            _bad.Insert(i, (ns, ne));
        }
    }

    /// <summary>Forgets every cached block so the next read goes to the device again (call after the partition table was rewritten).</summary>
    public void InvalidateCache()
    {
        lock (_cacheLock) { _cacheMap.Clear(); _cacheList.Clear(); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _handle.Dispose();
        lock (_cacheLock) { _cacheMap.Clear(); _cacheList.Clear(); }
    }
}
