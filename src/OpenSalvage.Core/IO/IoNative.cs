// P/Invoke declarations and small native helpers for the IO module. Everything here only reads, except the
// WriteFile / FlushFileBuffers / UpdateProperties members, which are used solely by the partition-table restore.
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace OpenSalvage.Core.IO;

internal static unsafe partial class IoNative
{
    public const uint GenericRead = 0x80000000;
    public const uint GenericWrite = 0x40000000;
    public const uint FileFlagWriteThrough = 0x80000000;
    public const uint IoctlDiskUpdateProperties = 0x00070140;
    public const uint FileShareRead = 1, FileShareWrite = 2;
    public const uint OpenExisting = 3;

    public const uint IoctlDiskGetDriveGeometryEx = 0x000700A0;
    public const uint IoctlDiskGetLengthInfo = 0x0007405C;
    public const uint IoctlDiskGetDriveLayoutEx = 0x00070050;
    public const uint IoctlStorageQueryProperty = 0x002D1400;
    public const uint IoctlVolumeGetVolumeDiskExtents = 0x00560000;
    public const uint FsctlAllowExtendedDasdIo = 0x00090083;

    public const int ErrorAccessDenied = 5;
    public const int ErrorMoreData = 234;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
    public static extern SafeFileHandle CreateFile(string fileName, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool ReadFile(SafeFileHandle handle, byte* buffer, uint bytesToRead, out uint bytesRead,
        System.Threading.NativeOverlapped* overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool WriteFile(SafeFileHandle handle, byte* buffer, uint bytesToWrite, out uint bytesWritten,
        System.Threading.NativeOverlapped* overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FlushFileBuffers(SafeFileHandle handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DeviceIoControl(SafeFileHandle handle, uint code, void* inBuffer, uint inSize,
        void* outBuffer, uint outSize, out uint bytesReturned, IntPtr overlapped);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetFinalPathNameByHandleW")]
    static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, char* buffer, uint length, uint flags);

    /// <summary>Volume device path (\\.\Volume{guid}) holding the given file/folder, following junctions and mount points. Null on failure.</summary>
    public static string? GetVolumeDevicePathOf(string path)
    {
        try
        {
            string? p = System.IO.Path.GetFullPath(path);
            // nearest existing ancestor directory (the destination file/folder may not exist yet)
            while (!string.IsNullOrEmpty(p) && !Directory.Exists(p)) p = System.IO.Path.GetDirectoryName(p);
            if (string.IsNullOrEmpty(p)) return null;
            using var h = CreateFile(p, 0, 7 /*share all*/, IntPtr.Zero, OpenExisting, 0x02000000 /*BACKUP_SEMANTICS*/, IntPtr.Zero);
            if (h.IsInvalid) return null;
            char* buf = stackalloc char[1024];
            uint n = GetFinalPathNameByHandle(h, buf, 1024, 0x1 /*VOLUME_NAME_GUID*/);
            if (n == 0 || n >= 1024) return null;
            string fin = new string(buf, 0, (int)n);
            int close = fin.IndexOf('}');
            if (!fin.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase) || close < 0) return null;
            return @"\\.\" + fin.Substring(4, close - 3);
        }
        catch { return null; }
    }

    public static string Win32Message(int error) => new Win32Exception(error).Message;

    /// <summary>Opens a device with desired access 0 (enough for property/geometry/extent IOCTLs, no admin needed). Null on failure.</summary>
    public static SafeFileHandle? OpenQuery(string path)
    {
        var h = CreateFile(path, 0, FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (h.IsInvalid) { h.Dispose(); return null; }
        return h;
    }

    public static bool Ioctl(SafeFileHandle h, uint code, ReadOnlySpan<byte> input, Span<byte> output, out int returned)
    {
        returned = 0;
        fixed (byte* pi = input)
        fixed (byte* po = output)
        {
            bool ok = DeviceIoControl(h, code, pi, (uint)input.Length, po, (uint)output.Length, out uint ret, IntPtr.Zero);
            returned = (int)ret;
            return ok;
        }
    }

    public static bool TryGetLength(SafeFileHandle h, out long length)
    {
        Span<byte> o = stackalloc byte[8];
        if (Ioctl(h, IoctlDiskGetLengthInfo, default, o, out int r) && r >= 8)
        {
            length = BitConverter.ToInt64(o);
            return length > 0;
        }
        length = 0;
        return false;
    }

    public static bool TryGetGeometry(SafeFileHandle h, out long diskSize, out int bytesPerSector)
    {
        diskSize = 0; bytesPerSector = 0;
        Span<byte> o = stackalloc byte[256];
        if (!Ioctl(h, IoctlDiskGetDriveGeometryEx, default, o, out int r) || r < 32) return false;
        int bps = BitConverter.ToInt32(o[20..]);
        long size = BitConverter.ToInt64(o[24..]);
        if (bps >= 512 && bps <= 65536 && (bps & (bps - 1)) == 0) bytesPerSector = bps;
        diskSize = size > 0 ? size : 0;
        return bytesPerSector != 0 || diskSize != 0;
    }

    /// <summary>Partition table as Windows sees it (IOCTL_DISK_GET_DRIVE_LAYOUT_EX). style: 0 MBR, 1 GPT, 2 RAW (not initialized).</summary>
    public static bool TryGetDriveLayout(SafeFileHandle h, out int style, out int count, out List<(long Offset, long Length)> parts)
    {
        style = -1; count = 0; parts = new List<(long Offset, long Length)>();
        int cap = 48 + 144 * 128;
        for (int attempt = 0; attempt < 6; attempt++)
        {
            byte[] buf = new byte[cap];
            if (Ioctl(h, IoctlDiskGetDriveLayoutEx, default, buf, out int r))
            {
                if (r < 48) return false;
                style = BitConverter.ToInt32(buf, 0);
                count = BitConverter.ToInt32(buf, 4);
                for (int i = 0; i < count && i < 4096; i++)
                {
                    int p = 48 + i * 144;
                    if (p + 144 > r) break;
                    long off = BitConverter.ToInt64(buf, p + 8), len = BitConverter.ToInt64(buf, p + 16);
                    if (len > 0 && off >= 0) parts.Add((off, len));
                }
                return true;
            }
            int err = Marshal.GetLastWin32Error();
            if (err != 122 && err != ErrorMoreData) return false;
            cap *= 4;
        }
        return false;
    }

    /// <summary>Disk numbers of every extent of a volume handle (first extent first). Empty on failure.</summary>
    public static List<int> GetVolumeDisks(SafeFileHandle h)
    {
        var result = new List<int>();
        Span<byte> o = stackalloc byte[8 + 24 * 32];
        bool ok = Ioctl(h, IoctlVolumeGetVolumeDiskExtents, default, o, out int r);
        if (!ok && Marshal.GetLastWin32Error() != ErrorMoreData) return result;
        if (!ok) r = o.Length;
        if (r < 8) return result;
        uint n = BitConverter.ToUInt32(o);
        for (int i = 0; i < n && i < 32; i++)
        {
            int p = 8 + i * 24;
            if (p + 24 > o.Length || (!ok && p + 24 > r)) break;
            int disk = BitConverter.ToInt32(o[p..]);
            if (disk >= 0 && !result.Contains(disk)) result.Add(disk);
        }
        return result;
    }

    /// <summary>Disk number of the first extent of the volume "\.\X:" (letter given as "X:"), or -1.</summary>
    public static int GetDiskOfVolumePath(string volumeDevicePath)
    {
        try
        {
            using var h = OpenQuery(volumeDevicePath);
            if (h == null) return -1;
            var d = GetVolumeDisks(h);
            return d.Count > 0 ? d[0] : -1;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return -1; }
    }
}
