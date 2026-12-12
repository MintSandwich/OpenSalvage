// Lists physical disks, volumes and describes image files. Never throws; works without administrator rights.
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace OpenSalvage.Core.IO;

public static class DeviceEnumerator
{
    public static bool IsElevated()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    // ------------------------------------------------------------------ physical disks

    public static List<DeviceInfo> GetPhysicalDisks()
    {
        var list = new List<DeviceInfo>();
        try
        {
            var letters = new Dictionary<int, List<string>>();
            var systemDisks = new HashSet<int>();
            MapLetters(letters, systemDisks);
            for (int n = 0; n < 64; n++)
            {
                try
                {
                    var di = DescribeDisk(n, letters, systemDisks);
                    if (di != null) list.Add(di);
                }
                catch { /* skip device */ }
            }
        }
        catch { /* return what we have */ }
        return list;
    }

    static void MapLetters(Dictionary<int, List<string>> map, HashSet<int> systemDisks)
    {
        string sysRoot = "";
        try { sysRoot = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ?? ""; } catch { }
        DriveInfo[] drives;
        try { drives = DriveInfo.GetDrives(); } catch { return; }
        foreach (var d in drives)
        {
            try
            {
                if (d.DriveType != DriveType.Fixed && d.DriveType != DriveType.Removable) continue;
                string name = d.Name;
                if (name.Length < 2 || name[1] != ':') continue;
                string letter = char.ToUpperInvariant(name[0]) + ":";
                using var h = IoNative.OpenQuery(@"\\.\" + letter);
                if (h == null) continue;
                foreach (int disk in IoNative.GetVolumeDisks(h))
                {
                    if (!map.TryGetValue(disk, out var l)) map[disk] = l = new List<string>();
                    if (!l.Contains(letter)) l.Add(letter);
                    if (sysRoot.Length >= 2 && char.ToUpperInvariant(sysRoot[0]) == letter[0]) systemDisks.Add(disk);
                }
            }
            catch { /* skip drive */ }
        }
    }

    static DeviceInfo? DescribeDisk(int n, Dictionary<int, List<string>> letters, HashSet<int> systemDisks)
    {
        string path = @"\\.\PhysicalDrive" + n;
        using var h = IoNative.OpenQuery(path);
        if (h == null) return null;

        long size = 0; int bps = 512;
        if (IoNative.TryGetGeometry(h, out long gsize, out int gbps))
        {
            size = gsize;
            if (gbps > 0) bps = gbps;
        }
        if (size <= 0 && IoNative.TryGetLength(h, out long lsize)) size = lsize;

        string? vendor = null, product = null, serial = null, bus = null;
        bool removable = false;
        QueryDescriptor(h, ref vendor, ref product, ref serial, ref bus, ref removable);

        var info = new DeviceInfo
        {
            Path = path,
            Kind = DeviceKind.PhysicalDisk,
            Size = size,
            SectorSize = bps,
            DiskNumber = n,
            BusType = bus,
            SerialNumber = serial,
            IsRemovable = removable || bus is "USB" or "SD" or "MMC" or "1394",
            IsSystemDisk = systemDisks.Contains(n),
        };
        string model = ((vendor ?? "") + " " + (product ?? "")).Trim();
        info.Model = model.Length > 0 ? model : null;
        if (letters.TryGetValue(n, out var ls) && ls.Count > 0) info.VolumeLetters = string.Join(", ", ls);

        var parts = new List<string> { "Disk " + n };
        if (info.Model != null) parts.Add(info.Model);
        parts.Add(size > 0 ? Fmt.Size(size) : "(no media)");
        if (!string.IsNullOrEmpty(bus)) parts.Add(bus);
        if (info.VolumeLetters != null) parts.Add(info.VolumeLetters);
        if (info.IsSystemDisk) parts.Add("SYSTEM DISK");
        if (IoNative.TryGetDriveLayout(h, out int style, out int pcount, out var layout))
        {
            info.PartitionStyle = style switch { 0 => "MBR", 1 => "GPT", 2 => "RAW", _ => null };
            info.PartitionCount = pcount;
            if (size > 0) info.UnallocatedBytes = Partitions.UnallocatedSpace.Find(size, layout, 1).Sum(g => g.Length);
            if (info.PartitionStyle == "RAW") parts.Add("NOT INITIALIZED — all unallocated");
            else if (info.PartitionStyle != null && layout.Count == 0) parts.Add("no partitions — all unallocated");
            else if (info.UnallocatedBytes >= 64L << 20) parts.Add(Fmt.Size(info.UnallocatedBytes) + " unallocated");
        }
        info.DisplayName = string.Join(" \u2014 ", parts);
        return info;
    }

    static void QueryDescriptor(SafeFileHandle h, ref string? vendor, ref string? product, ref string? serial,
        ref string? bus, ref bool removable)
    {
        Span<byte> q = stackalloc byte[12]; // STORAGE_PROPERTY_QUERY: StorageDeviceProperty (0), PropertyStandardQuery (0)
        q.Clear();
        Span<byte> o = stackalloc byte[1024];
        if (!IoNative.Ioctl(h, IoNative.IoctlStorageQueryProperty, q, o, out int r) || r < 36) return;
        removable = o[10] != 0;
        vendor = ReadAscii(o[..r], BitConverter.ToUInt32(o[12..]));
        product = ReadAscii(o[..r], BitConverter.ToUInt32(o[16..]));
        serial = ReadAscii(o[..r], BitConverter.ToUInt32(o[24..]));
        bus = BusName(BitConverter.ToUInt32(o[28..]));
    }

    static string? ReadAscii(ReadOnlySpan<byte> data, uint offset)
    {
        if (offset == 0 || offset >= data.Length) return null;
        var s = data[(int)offset..];
        int end = s.IndexOf((byte)0);
        if (end >= 0) s = s[..end];
        string t = Encoding.ASCII.GetString(s).Trim();
        return t.Length == 0 ? null : t;
    }

    static string? BusName(uint t) => t switch
    {
        1 => "SCSI", 2 => "ATAPI", 3 => "ATA", 4 => "1394", 5 => "SSA", 6 => "Fibre", 7 => "USB", 8 => "RAID",
        9 => "iSCSI", 10 => "SAS", 11 => "SATA", 12 => "SD", 13 => "MMC", 14 => "Virtual", 15 => "Virtual",
        16 => "Spaces", 17 => "NVMe", 18 => "SCM", 19 => "UFS", _ => null,
    };

    // ------------------------------------------------------------------ volumes

    public static List<DeviceInfo> GetVolumes()
    {
        var list = new List<DeviceInfo>();
        DriveInfo[] drives;
        try { drives = DriveInfo.GetDrives(); } catch { return list; }
        var systemDisks = new HashSet<int>();
        try
        {
            string sys = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ?? "";
            if (sys.Length >= 2) { int sd = IoNative.GetDiskOfVolumePath(@"\\.\" + char.ToUpperInvariant(sys[0]) + ":"); if (sd >= 0) systemDisks.Add(sd); }
        }
        catch { }
        foreach (var d in drives)
        {
            try
            {
                if (d.DriveType != DriveType.Fixed && d.DriveType != DriveType.Removable) continue;
                string name = d.Name;
                if (name.Length < 2 || name[1] != ':') continue;
                string letter = char.ToUpperInvariant(name[0]) + ":";
                string path = @"\\.\" + letter;
                using var h = IoNative.OpenQuery(path);
                if (h == null) continue;

                int disk = -1;
                var disks = IoNative.GetVolumeDisks(h);
                if (disks.Count > 0) disk = disks[0];

                long size = 0; int bps = 512;
                if (!IoNative.TryGetLength(h, out size))
                {
                    if (IoNative.TryGetGeometry(h, out long gs, out int gb)) { size = gs; if (gb > 0) bps = gb; }
                }
                string? fs = null, label = null;
                try
                {
                    if (d.IsReady)
                    {
                        fs = d.DriveFormat;
                        label = d.VolumeLabel;
                        if (size <= 0) size = d.TotalSize;
                    }
                }
                catch { /* not ready */ }
                if (size <= 0) continue;

                var info = new DeviceInfo
                {
                    Path = path,
                    Kind = DeviceKind.Volume,
                    Size = size,
                    SectorSize = bps,
                    DiskNumber = disk,
                    FileSystem = string.IsNullOrEmpty(fs) ? null : fs,
                    Label = string.IsNullOrEmpty(label) ? null : label,
                    VolumeLetters = letter,
                    IsRemovable = d.DriveType == DriveType.Removable,
                    IsSystemDisk = disk >= 0 && systemDisks.Contains(disk),
                };
                var sb = new StringBuilder("Volume ").Append(letter);
                if (info.Label != null) sb.Append(" \"").Append(info.Label).Append('"');
                sb.Append(" \u2014 ").Append(info.FileSystem ?? "unknown file system");
                sb.Append(" \u2014 ").Append(Fmt.Size(size));
                if (disk >= 0) sb.Append(" (Disk ").Append(disk).Append(')');
                info.DisplayName = sb.ToString();
                list.Add(info);
            }
            catch { /* skip drive */ }
        }
        return list;
    }

    // ------------------------------------------------------------------ image files

    public static DeviceInfo DescribeImageFile(string path)
    {
        long size = 0;
        try
        {
            using var h = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            try { size = DiskReader.GetImageLength(h); }
            catch (NotSupportedException) { size = RandomAccess.GetLength(h); }
        }
        catch { /* leave size 0 */ }
        string name;
        try { name = Path.GetFileName(path); } catch { name = path; }
        return new DeviceInfo
        {
            Path = path,
            Kind = DeviceKind.ImageFile,
            Size = size,
            SectorSize = 512,
            DiskNumber = -1,
            DisplayName = $"Image: {name} \u2014 {Fmt.Size(size)}",
        };
    }
}
