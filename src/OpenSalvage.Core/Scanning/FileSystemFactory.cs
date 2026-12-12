// M5 — opens the right file-system driver for a partition. Never throws except for cancellation / device loss.
using OpenSalvage.Core.FileSystems.Fat;
using OpenSalvage.Core.FileSystems.Ntfs;
using OpenSalvage.Core.Partitions;

namespace OpenSalvage.Core.Scanning;

public static class FileSystemFactory
{
    /// <summary>Opens the file system located at <paramref name="offset"/>; null when unsupported, unrecognised or damaged.</summary>
    public static IFileSystemVolume? TryOpen(IDiskReader disk, long offset, BootSectorInfo? boot = null)
    {
        ArgumentNullException.ThrowIfNull(disk);
        if (offset < 0) return null;
        try
        {
            boot ??= FsDetector.Probe(disk, offset);
            if (boot == null) return null;
            switch (boot.Type)
            {
                case FsType.Ntfs: return NtfsVolume.TryOpen(disk, offset, boot);
                case FsType.Fat12:
                case FsType.Fat16:
                case FsType.Fat32: return FatVolume.TryOpen(disk, offset, boot);
                case FsType.ExFat: return ExFatVolume.TryOpen(disk, offset, boot);
                default: return null;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (DeviceLostException) { throw; }
        catch { return null; }
    }
}
