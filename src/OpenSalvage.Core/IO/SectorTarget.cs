// The ONLY code in OpenSalvage that opens a source for writing. Used by the partition-table restore / undo.
// Safety: only a physical disk (\\.\PhysicalDriveN) or an existing image file can be opened; every write must be
// whole sectors, inside the usable image data (a fixed-VHD footer is never touched) and inside the regions the
// caller declared as partition-table sectors (SetAllowed). Anything else throws before a byte is written.
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace OpenSalvage.Core.IO;

internal sealed unsafe class SectorTarget : IDisposable
{
    const int MaxIo = 1 << 20;
    static readonly Regex PhysicalRx = new(@"^\\\\\.\\PhysicalDrive\d+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Test seams for the rollback tests. Always null in the app: they are internal, there is no setting, environment
    // variable or command-line switch for them, and only an assembly named in InternalsVisibleTo can assign them.
    internal static Action<string, long, int>? TestBeforeIo;   // ("read"|"write"|"flush", offset, length); may throw
    internal static Action<long, byte[]>? TestAfterRead;       // may alter the bytes that were just read

    readonly SafeFileHandle _h;
    List<(long Start, long End)>? _allowed;

    public string Path { get; }
    public long Length { get; }
    public int SectorSize { get; }
    public bool IsDevice { get; }

    SectorTarget(string path, SafeFileHandle h, long length, int sector, bool device)
    {
        Path = path; _h = h; Length = length; SectorSize = sector; IsDevice = device;
    }

    /// <summary>Null when the path may be used as a restore target; otherwise a plain-language reason.</summary>
    public static string? CheckPath(string? path, out bool isDevice)
    {
        isDevice = false;
        if (string.IsNullOrWhiteSpace(path)) return "No disk or image file was given.";
        string p = path.Trim();
        const string volumeMsg = "A partition table can only be written to a whole physical disk (\\\\.\\PhysicalDriveN) or to an image file, never to a drive letter or a volume.";
        if (p.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            if (!PhysicalRx.IsMatch(p)) return volumeMsg;
            isDevice = true;
            return null;
        }
        if (p.StartsWith(@"\\?\", StringComparison.Ordinal) && !(p.Length > 5 && p[5] == ':')) return volumeMsg;
        try
        {
            if (!File.Exists(p))
                return Directory.Exists(p) || (p.Length <= 3 && p.Length >= 2 && p[1] == ':')
                    ? volumeMsg
                    : $"The image file '{p}' does not exist.";
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            return $"'{p}' is not a valid file path.";
        }
        return null;
    }

    public static SectorTarget Open(string path)
    {
        string? err = CheckPath(path, out bool dev);
        if (err != null) throw new InvalidOperationException(err);
        return dev ? OpenDevice(path.Trim()) : OpenImage(path.Trim());
    }

    static SectorTarget OpenDevice(string path)
    {
        var h = IoNative.CreateFile(path, IoNative.GenericRead | IoNative.GenericWrite,
            IoNative.FileShareRead | IoNative.FileShareWrite, IntPtr.Zero, IoNative.OpenExisting,
            IoNative.FileFlagWriteThrough, IntPtr.Zero);
        if (h.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            h.Dispose();
            if (err == IoNative.ErrorAccessDenied)
                throw new UnauthorizedAccessException($"Windows did not allow writing to {path}. Run OpenSalvage as administrator, and make sure no program has the disk locked.");
            if (err == 2 || err == 3) throw new FileNotFoundException($"Device {path} was not found.", path);
            throw new IOException($"Cannot open {path} for writing: {IoNative.Win32Message(err)}");
        }
        try
        {
            long length = 0; int bps = 0;
            if (!IoNative.TryGetLength(h, out length))
            {
                if (IoNative.TryGetGeometry(h, out long gsize, out int gbps)) { length = gsize; bps = gbps; }
            }
            if (bps == 0 && IoNative.TryGetGeometry(h, out _, out int b2)) bps = b2;
            if (bps == 0) bps = 512;
            if (length <= 0) throw new IOException($"Cannot determine the size of {path}.");
            return new SectorTarget(path, h, length, bps, true);
        }
        catch { h.Dispose(); throw; }
    }

    static SectorTarget OpenImage(string path)
    {
        SafeFileHandle h;
        try
        {
            h = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite, FileOptions.WriteThrough);
        }
        catch (UnauthorizedAccessException)
        {
            throw new UnauthorizedAccessException($"The image file '{path}' cannot be opened for writing (read-only file or no permission).");
        }
        try
        {
            long len = DiskReader.GetImageLength(h);   // same logic as the reader: a fixed-VHD footer is excluded
            return new SectorTarget(path, h, len, 512, false);
        }
        catch (NotSupportedException ex) { h.Dispose(); throw new InvalidOperationException(ex.Message); }
        catch { h.Dispose(); throw; }
    }

    /// <summary>Declares the byte ranges [start, end) that may be written. Must be called before Write.</summary>
    public void SetAllowed(IEnumerable<(long Start, long End)> regions) => _allowed = new List<(long, long)>(regions);

    public byte[] Read(long offset, int length)
    {
        var data = ReadCore(offset, length);
        TestAfterRead?.Invoke(offset, data);
        return data;
    }

    byte[] ReadCore(long offset, int length)
    {
        var data = new byte[length];
        if (length == 0) return data;
        if (offset < 0 || length < 0 || offset % SectorSize != 0 || length % SectorSize != 0 || offset + length > Length)
            throw new InvalidOperationException("Internal error: unaligned or out-of-range read of the target.");
        TestBeforeIo?.Invoke("read", offset, length);
        if (!IsDevice)
        {
            int got = 0;
            while (got < length)
            {
                int n = RandomAccess.Read(_h, data.AsSpan(got), offset + got);
                if (n <= 0) throw new IOException($"Unexpected end of {Path} while reading.");
                got += n;
            }
            return data;
        }
        byte* buf = (byte*)NativeMemory.AlignedAlloc((nuint)Math.Min(length, MaxIo), 4096);
        try
        {
            for (int done = 0; done < length;)
            {
                int n = Math.Min(MaxIo, length - done);
                int got = 0;
                while (got < n)
                {
                    long o = offset + done + got;
                    var ov = new System.Threading.NativeOverlapped { OffsetLow = (int)(o & 0xFFFFFFFF), OffsetHigh = (int)(o >> 32) };
                    if (!IoNative.ReadFile(_h, buf + got, (uint)(n - got), out uint r, &ov))
                        throw new IOException($"Read error on {Path}: {IoNative.Win32Message(Marshal.GetLastWin32Error())}");
                    if (r == 0) throw new IOException($"Unexpected end of {Path} while reading.");
                    got += (int)r;
                }
                new ReadOnlySpan<byte>(buf, n).CopyTo(data.AsSpan(done));
                done += n;
            }
        }
        finally { NativeMemory.AlignedFree(buf); }
        return data;
    }

    public void Write(long offset, ReadOnlySpan<byte> data)
    {
        if (_allowed == null) throw new InvalidOperationException("Internal error: no write regions were declared.");
        if (data.Length == 0 || offset < 0 || offset % SectorSize != 0 || data.Length % SectorSize != 0 || offset + data.Length > Length)
            throw new InvalidOperationException("Refused: a write is not whole sectors or lies outside the usable disk.");
        long end = offset + data.Length;
        bool ok = false;
        foreach (var (s, e) in _allowed) if (offset >= s && end <= e) { ok = true; break; }
        if (!ok) throw new InvalidOperationException("Refused: a write lies outside the partition-table sectors.");
        TestBeforeIo?.Invoke("write", offset, data.Length);

        if (!IsDevice)
        {
            RandomAccess.Write(_h, data, offset);
            return;
        }
        byte* buf = (byte*)NativeMemory.AlignedAlloc((nuint)Math.Min(data.Length, MaxIo), 4096);
        try
        {
            for (int done = 0; done < data.Length;)
            {
                int n = Math.Min(MaxIo, data.Length - done);
                data.Slice(done, n).CopyTo(new Span<byte>(buf, n));
                int put = 0;
                while (put < n)
                {
                    long o = offset + done + put;
                    var ov = new System.Threading.NativeOverlapped { OffsetLow = (int)(o & 0xFFFFFFFF), OffsetHigh = (int)(o >> 32) };
                    if (!IoNative.WriteFile(_h, buf + put, (uint)(n - put), out uint w, &ov))
                        throw new IOException($"Write error on {Path}: {IoNative.Win32Message(Marshal.GetLastWin32Error())}");
                    if (w == 0) throw new IOException($"Write to {Path} made no progress.");
                    put += (int)w;
                }
                done += n;
            }
        }
        finally { NativeMemory.AlignedFree(buf); }
    }

    public void Flush()
    {
        TestBeforeIo?.Invoke("flush", 0, 0);
        if (IsDevice)
        {
            if (!IoNative.FlushFileBuffers(_h))
                throw new IOException($"Flushing {Path} failed: {IoNative.Win32Message(Marshal.GetLastWin32Error())}");
        }
        else RandomAccess.FlushToDisk(_h);
    }

    /// <summary>Asks Windows to re-read the partition table (devices only). False if not a device or the call failed.</summary>
    public bool NotifyWindows()
    {
        if (!IsDevice) return false;
        return IoNative.Ioctl(_h, IoNative.IoctlDiskUpdateProperties, default, default, out _);
    }

    public void Dispose() => _h.Dispose();
}
