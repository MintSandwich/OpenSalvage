// Prevents writing recovered data onto the disk that is being recovered from.
using System.Text.RegularExpressions;

namespace OpenSalvage.Core.IO;

public static class DeviceGuard
{
    static readonly Regex PhysicalRx = new(@"^\\\\\.\\PhysicalDrive(\d+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex VolumeRx = new(@"^\\\\\.\\([A-Za-z]):\\?$", RegexOptions.CultureInvariant);

    public static int GetDiskNumberForDevice(string devicePath)
    {
        try
        {
            if (string.IsNullOrEmpty(devicePath)) return -1;
            var m = PhysicalRx.Match(devicePath);
            if (m.Success) return int.TryParse(m.Groups[1].Value, out int n) ? n : -1;
            var v = VolumeRx.Match(devicePath);
            if (v.Success) return IoNative.GetDiskOfVolumePath(@"\\.\" + char.ToUpperInvariant(v.Groups[1].Value[0]) + ":");
            if (devicePath.StartsWith(@"\\.\Volume{", StringComparison.OrdinalIgnoreCase))
                return IoNative.GetDiskOfVolumePath(devicePath.TrimEnd('\\'));
        }
        catch { }
        return -1;
    }

    public static int GetDiskNumberForPath(string fileOrFolderPath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(fileOrFolderPath)) return -1;
            string root = Path.GetPathRoot(Path.GetFullPath(fileOrFolderPath)) ?? "";
            if (root.Length < 2 || root[1] != ':' || root.StartsWith(@"\\", StringComparison.Ordinal)) return -1;
            return IoNative.GetDiskOfVolumePath(@"\\.\" + char.ToUpperInvariant(root[0]) + ":");
        }
        catch { return -1; }
    }

    public static bool IsSameDisk(string destinationPath, string sourcePath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(destinationPath) || string.IsNullOrWhiteSpace(sourcePath)) return false;
            if (!sourcePath.StartsWith(@"\\.\", StringComparison.Ordinal)) return false; // image file source
            string root = Path.GetPathRoot(Path.GetFullPath(destinationPath)) ?? "";
            bool letterRoot = root.Length >= 2 && root[1] == ':' && !root.StartsWith(@"\\", StringComparison.Ordinal);
            var v = VolumeRx.Match(sourcePath);
            if (v.Success && letterRoot && char.ToUpperInvariant(root[0]) == char.ToUpperInvariant(v.Groups[1].Value[0]))
                return true;

            // disks (every extent) behind the source
            var src = new HashSet<int>();
            var pm = PhysicalRx.Match(sourcePath);
            if (pm.Success) { if (int.TryParse(pm.Groups[1].Value, out int n) && n >= 0) src.Add(n); }
            else if (v.Success) AddDisks(src, @"\\.\" +char.ToUpperInvariant(v.Groups[1].Value[0]) + ":");
            else if (sourcePath.StartsWith(@"\\.\Volume{", StringComparison.OrdinalIgnoreCase)) AddDisks(src, sourcePath.TrimEnd('\\'));
            if (src.Count == 0) return false;

            // disks behind the destination: its drive letter and the volume it really resolves to
            // (mounted folders / junctions may point at a different volume than the drive letter).
            var dst = new HashSet<int>();
            if (letterRoot) AddDisks(dst, @"\\.\" +char.ToUpperInvariant(root[0]) + ":");
            string? vol = IoNative.GetVolumeDevicePathOf(destinationPath);
            if (vol != null) AddDisks(dst, vol);
            foreach (int d in dst) if (src.Contains(d)) return true;
            return false;
        }
        catch { return false; }
    }

    static void AddDisks(HashSet<int> set, string volumeDevicePath)
    {
        try
        {
            using var h = IoNative.OpenQuery(volumeDevicePath);
            if (h == null) return;
            foreach (int d in IoNative.GetVolumeDisks(h)) set.Add(d);
        }
        catch { }
    }
}
