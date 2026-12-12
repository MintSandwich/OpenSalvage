// OpenSalvage shared contracts. Every module compiles against this file: do NOT change it
// without updating docs/SPEC.md. All types live in namespace OpenSalvage.Core.
using System.Collections.Concurrent;

namespace OpenSalvage.Core;

public enum FsType { Unknown = 0, Ntfs, Fat12, Fat16, Fat32, ExFat, ReFS, Ext, HfsPlus, Apfs, BitLocker }
public enum FileSource : byte { Unknown = 0, Ntfs, Fat, ExFat, NtfsOrphan, Carved, Virtual }
/// <summary>Good = data intact as far as we can tell; Partial = some clusters reused; Poor = damaged/suspicious;
/// Overwritten = data area reused by other files; Zeroed = data reads as all zeros (TRIM/wiped); NoData = no data location known.</summary>
public enum Recoverability : byte { Unknown = 0, Good, Partial, Poor, Overwritten, Zeroed, NoData }
public enum FileCategory : byte { Unknown = 0, Folder, Image, Video, Audio, Document, Archive, Email, Database, Executable, Text, Other }
public enum CompressionKind : byte { None = 0, Lznt1 }
public enum DeviceKind { PhysicalDisk, Volume, ImageFile }
public enum ConflictMode { Rename, Overwrite, Skip }

/// <summary>A contiguous byte range of the source device. Sparse runs read as zeros (DeviceOffset ignored).</summary>
public readonly record struct DataRun(long DeviceOffset, long Length, bool Sparse = false);

/// <summary>One file or folder found by any scanner. Folders are items with IsDirectory = true.</summary>
public sealed class RecoveredItem
{
    public long Id;                       // unique in the session (ScanSession.NewId())
    public long ParentId = -1;            // -1 = top level (root node)
    public string Name = "";
    public bool IsDirectory;
    public bool IsDeleted;                // deleted / lost (orphan) / carved files are true
    public long Size;                     // logical size in bytes
    public long ValidLength = -1;         // bytes at or beyond this read as zeros (NTFS initialized size); -1 = Size
    public long CreatedUtcTicks;          // 0 = unknown
    public long ModifiedUtcTicks;         // 0 = unknown
    public FileSource Source;
    public Recoverability Quality;
    public FileCategory Category;         // set automatically by ScanSession.Add when Unknown
    public CompressionKind Compression;
    public int CompressionUnitBytes;      // NTFS compression unit in bytes (cluster size << 4 normally)
    public DataRun[] Runs = Array.Empty<DataRun>(); // file data in logical order (VCN order for NTFS)
    public byte[]? ResidentData;          // small NTFS files stored inside the MFT record (Runs empty)
    public string? Note;                  // human readable remark ("compressed", "EFS encrypted", ...)
    public int VolumeIndex = -1;          // index into ScanSession.Partitions, -1 = none
    public bool Checked;                  // UI selection state (persisted in sessions)

    private string? _ext;

    public DateTime? Created => CreatedUtcTicks > 0 ? new DateTime(CreatedUtcTicks, DateTimeKind.Utc) : null;
    public DateTime? Modified => ModifiedUtcTicks > 0 ? new DateTime(ModifiedUtcTicks, DateTimeKind.Utc) : null;

    /// <summary>Lower-case extension without the dot, "" when none (or for folders).</summary>
    public string Extension
    {
        get
        {
            if (_ext != null) return _ext;
            if (IsDirectory) return _ext = "";
            int i = Name.LastIndexOf('.');
            return _ext = i > 0 && i < Name.Length - 1 ? Name[(i + 1)..].ToLowerInvariant() : "";
        }
    }

    /// <summary>Device offset where the file data starts, or -1 (resident, no runs, or first run sparse).</summary>
    public long FirstDataOffset => Runs.Length > 0 && !Runs[0].Sparse ? Runs[0].DeviceOffset : -1;

    public long RunsLength { get { long t = 0; foreach (var r in Runs) t += r.Length; return t; } }

    public override string ToString() => Name;
}

public sealed class DeviceInfo
{
    public string Path = "";              // \\.\PhysicalDrive1, \\.\E:, or an image file path
    public string DisplayName = "";
    public DeviceKind Kind;
    public long Size;
    public int SectorSize = 512;
    public int DiskNumber = -1;           // physical disk number (-1 unknown / image)
    public string? Model, BusType, SerialNumber, FileSystem, Label;
    public string? VolumeLetters;         // e.g. "E:, F:" (physical disks)
    public bool IsSystemDisk;             // holds the running Windows installation
    public bool IsRemovable;
    public string? PartitionStyle;        // "MBR", "GPT", "RAW" (not initialized), null = unknown
    public int PartitionCount = -1;       // entries in the partition table (-1 unknown)
    public long UnallocatedBytes = -1;    // bytes not covered by any partition (-1 unknown)
    public override string ToString() => DisplayName;
}

public sealed class PartitionInfo
{
    public int Index;                     // 1-based display index
    public long Offset;                   // bytes from device start
    public long Length;                   // bytes
    public string Scheme = "";            // "MBR", "GPT", "Whole device", "Found"
    public string TypeName = "";          // "Basic data", "MBR 0x07 (NTFS/exFAT)", ...
    public FsType FileSystem;
    public string? Label;
    public bool IsLost;                   // found by searching, not present in the partition table
    public string DisplayName =>
        $"Partition {Index}: {FsNames.Of(FileSystem)}{(string.IsNullOrEmpty(Label) ? "" : $" \"{Label}\"")} — {Fmt.Size(Length)} at {Fmt.Size(Offset)}{(IsLost ? " — lost/found" : "")}";
    public override string ToString() => DisplayName;
}

/// <summary>Parsed boot sector (see docs/SPEC.md M1 for field offsets). Unused fields stay 0.</summary>
public sealed class BootSectorInfo
{
    public FsType Type;
    public int BytesPerSector;
    public int SectorsPerCluster;
    public long TotalSectors;             // NTFS: excludes the backup boot sector; exFAT: VolumeLength
    public long VolumeBytes => TotalSectors * BytesPerSector;
    public int ClusterSize => BytesPerSector * SectorsPerCluster;
    public string? Label;
    public ulong SerialNumber;
    // NTFS
    public long MftLcn, MftMirrLcn;
    public int MftRecordSize;
    // FAT12/16/32
    public int ReservedSectors, NumFats, RootEntryCount;
    public long SectorsPerFat;
    public uint RootCluster;              // FAT32 only
    // exFAT
    public long FatOffsetSectors, FatLengthSectors, ClusterHeapOffsetSectors, ClusterCount;
    public uint RootDirCluster;
}

/// <summary>Parsed NTFS MFT record (produced by MftRecordParser; used for orphan/"lost MFT" recovery).</summary>
public sealed class MftRecordInfo
{
    public uint RecordNumber = uint.MaxValue; // from header offset 0x2C (NTFS 3.1+); MaxValue = unknown
    public ushort Sequence;
    public bool InUse;
    public bool IsDirectory;
    public ulong BaseRecordRef;           // 0 = this is a base record
    public string? Name;                  // best $FILE_NAME (Win32 > Win32&DOS > POSIX > DOS)
    public ulong ParentRef;               // low 48 bits = parent record number, high 16 bits = parent sequence
    public long CreatedUtcTicks, ModifiedUtcTicks;
    public long DataSize, ValidLength, AllocatedSize;
    public bool HasData;                  // unnamed $DATA attribute present (resident or not)
    public byte[]? ResidentData;
    public List<(long Lcn, long Clusters)>? Runs; // unnamed $DATA runlist piece(s) in VCN order; Lcn = -1 means sparse
    public long DataStartVcn;             // VCN where Runs begins (0 unless this record only holds a later piece)
    public bool Compressed, Encrypted, Sparse;
    public int CompressionUnitExponent;   // usually 4 (16 clusters) when Compressed
    public bool HasAttributeList;
}

public sealed class PendingMftRecord
{
    public long DeviceOffset;             // where the raw record was found on the device
    public MftRecordInfo Record = null!;
}

public sealed class ScanOptions
{
    public long RangeStart;               // deep scan range in bytes
    public long RangeEnd = -1;            // -1 = end of device
    public bool SearchLostPartitions = true;
    public bool FindMftRecords = true;    // deep scan: collect orphan NTFS MFT records (recovers names after a format)
    public bool Carve = true;             // deep scan: signature-based file carving
    public IReadOnlySet<string>? CarveExtensions; // null = all supported types
    public bool SkipKnownFiles = true;    // don't carve a file that starts where an already-listed file starts
    public int ScanStepBytes = 512;       // signature check alignment (raised to the device sector size if larger)
}

public sealed class RecoveryOptions
{
    public string DestinationFolder = "";
    public bool KeepFolderStructure = true;
    public bool RestoreTimestamps = true;
    public bool SkipZeroFilled;           // do not keep files whose content is entirely zero (erased by TRIM)
    public ConflictMode OnConflict = ConflictMode.Rename;
    public bool WriteReport = true;
}

public sealed class RecoveryResult
{
    public int Recovered, Failed, Skipped, ZeroFilled;
    public long BytesWritten;
    public bool Cancelled;
    public string? ReportPath;
    public readonly List<string> Errors = new();
}

/// <summary>Pause / resume / cancel handle shared between the UI and a background operation.</summary>
public sealed class OperationControl : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private readonly ManualResetEventSlim _gate = new(true);
    public CancellationToken Token => _cts.Token;
    public bool IsPaused => !_gate.IsSet;
    public bool IsCancelled => _cts.IsCancellationRequested;
    public void Pause() { if (!_cts.IsCancellationRequested) _gate.Reset(); }
    public void Resume() => _gate.Set();
    public void Cancel() { _cts.Cancel(); _gate.Set(); }
    /// <summary>Blocks while paused; throws OperationCanceledException once cancelled. Call often from worker loops.</summary>
    public void Checkpoint()
    {
        if (!_gate.IsSet) _gate.Wait(_cts.Token);
        _cts.Token.ThrowIfCancellationRequested();
    }
    public void Dispose() { _cts.Dispose(); _gate.Dispose(); }
}

/// <summary>Progress snapshot written by workers and polled by the UI (timer). Numeric fields: use Interlocked/Volatile.</summary>
public sealed class OperationStatus
{
    private string _phase = "", _detail = "", _unit = "bytes";
    public string Phase { get => Volatile.Read(ref _phase); set => Volatile.Write(ref _phase, value ?? ""); }
    public string Detail { get => Volatile.Read(ref _detail); set => Volatile.Write(ref _detail, value ?? ""); }
    /// <summary>"bytes", "records" or "files": unit of Done/Total.</summary>
    public string Unit { get => Volatile.Read(ref _unit); set => Volatile.Write(ref _unit, value ?? "bytes"); }
    public long Done;
    public long Total;                    // 0 = unknown (show an indeterminate progress bar)
    public long ItemsDone, ItemsTotal;    // e.g. files recovered / to recover
    public long Errors, BadSectors, CurrentOffset;
    public long ScannedBytes, ZeroBytes;  // deep scan: how much of the scanned area is all-zero (TRIM indicator)
    public readonly ConcurrentQueue<string> Log = new();

    public void SetPhase(string phase, long total, string unit = "bytes")
    {
        Interlocked.Exchange(ref Done, 0);
        Interlocked.Exchange(ref Total, total);
        Unit = unit;
        Phase = phase;
    }
    public void AddLog(string message)
    {
        Log.Enqueue($"{DateTime.Now:HH:mm:ss}  {message}");
        while (Log.Count > 5000 && Log.TryDequeue(out _)) { }
    }
}

public interface IDiskReader : IDisposable
{
    string Path { get; }
    long Length { get; }
    int SectorSize { get; }
    bool IsDevice { get; }
    /// <summary>Thread-safe positional read of buffer.Length bytes at any byte offset (alignment handled internally).
    /// Returns bytes read (fewer only at end of device). Unreadable sectors are zero-filled and counted in BadSectorCount.
    /// Throws DeviceLostException when the device disappears.</summary>
    int Read(long offset, Span<byte> buffer);
    long BadSectorCount { get; }
}

public sealed class DeviceLostException : IOException
{
    public DeviceLostException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>Receives scan results. Implemented by ScanSession (thread-safe).</summary>
public interface IScanSink
{
    long NewId();
    void Add(RecoveredItem item);
}

public interface IFileSystemVolume
{
    FsType Type { get; }
    long PartitionOffset { get; }
    long Length { get; }
    int ClusterSize { get; }
    string? Label { get; }
    /// <summary>Adds every file and folder (existing and deleted) to the sink. Top-level entries get ParentId = rootId.
    /// Sets RecoveredItem.VolumeIndex = volumeIndex. Calls ctl.Checkpoint() regularly and updates status.</summary>
    void Enumerate(IScanSink sink, long rootId, int volumeIndex, OperationControl ctl, OperationStatus status);
}

public static class FsNames
{
    public static string Of(FsType t) => t switch
    {
        FsType.Ntfs => "NTFS", FsType.Fat12 => "FAT12", FsType.Fat16 => "FAT16", FsType.Fat32 => "FAT32",
        FsType.ExFat => "exFAT", FsType.ReFS => "ReFS", FsType.Ext => "ext2/3/4", FsType.HfsPlus => "HFS+",
        FsType.Apfs => "APFS", FsType.BitLocker => "BitLocker", _ => "Unknown",
    };
    public static bool IsSupported(FsType t) => t is FsType.Ntfs or FsType.Fat12 or FsType.Fat16 or FsType.Fat32 or FsType.ExFat;
}

public static class TimeUtil
{
    static readonly long MinTicks = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;
    static readonly long MaxTicks = new DateTime(2100, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;

    /// <summary>Windows FILETIME (100 ns since 1601 UTC) to UTC ticks; 0 if invalid or outside 1970..2100.</summary>
    public static long FromFileTime(long fileTime)
    {
        if (fileTime <= 0 || fileTime > DateTime.MaxValue.ToFileTimeUtc()) return 0;
        long t = DateTime.FromFileTimeUtc(fileTime).Ticks;
        return t < MinTicks || t > MaxTicks ? 0 : t;
    }

    /// <summary>FAT/exFAT date+time to UTC ticks. utcOffsetMinutes null = timestamp is local time. 0 if invalid.</summary>
    public static long FromDos(ushort date, ushort time, int tenMs = 0, int? utcOffsetMinutes = null)
    {
        int day = date & 0x1F, month = (date >> 5) & 0x0F, year = 1980 + (date >> 9);
        int sec = (time & 0x1F) * 2, min = (time >> 5) & 0x3F, hour = time >> 11;
        if (day < 1 || month < 1 || month > 12 || day > DateTime.DaysInMonth(year, month) || hour > 23 || min > 59 || sec > 59) return 0;
        try
        {
            var dt = new DateTime(year, month, day, hour, min, sec, DateTimeKind.Unspecified).AddMilliseconds(Math.Clamp(tenMs, 0, 199) * 10);
            if (utcOffsetMinutes is int off) return DateTime.SpecifyKind(dt.AddMinutes(-off), DateTimeKind.Utc).Ticks;
            return DateTime.SpecifyKind(dt, DateTimeKind.Local).ToUniversalTime().Ticks;
        }
        catch (ArgumentException) { return 0; }
    }
}

public static class FileTypes
{
    static readonly Dictionary<string, FileCategory> Map = Build();

    static Dictionary<string, FileCategory> Build()
    {
        var d = new Dictionary<string, FileCategory>(StringComparer.OrdinalIgnoreCase);
        void Add(FileCategory c, string exts) { foreach (var e in exts.Split(' ', StringSplitOptions.RemoveEmptyEntries)) d[e] = c; }
        Add(FileCategory.Text, "txt log csv tsv md json xml html htm xhtml css js ini cfg conf yaml yml toml sql py cs java c cpp h hpp go rs php rb pl sh lua srt nfo");
        Add(FileCategory.Image, "jpg jpeg jpe jfif png gif bmp dib tif tiff webp heic heif avif ico cur psd psb cr2 cr3 crw nef nrw arw srf sr2 dng orf rw2 raf pef x3f srw svg svgz jp2 j2k jxl tga xcf eps ai pcx wmf emf dds exr hdr");
        Add(FileCategory.Video, "mp4 m4v mov qt avi mkv webm wmv asf flv f4v mpg mpeg mpe m2v vob ts mts m2ts 3gp 3g2 ogv rm rmvb divx mxf dv");
        Add(FileCategory.Audio, "mp3 wav flac ogg oga opus m4a m4b aac wma aiff aif aifc mid midi amr ape wv ra au snd mka ac3 dts caf");
        Add(FileCategory.Document, "pdf doc docx docm dot dotx xls xlsx xlsm xlsb xlt xltx ppt pptx pptm pps ppsx pot potx odt ods odp odg rtf wpd wps pages numbers key epub mobi azw azw3 djvu chm xps oxps vsd vsdx pub one tex");
        Add(FileCategory.Archive, "zip rar 7z gz tgz bz2 tbz2 xz txz tar cab iso img zst lz lzma lzh arj z cpio dmg vhd vhdx vmdk wim");
        Add(FileCategory.Email, "eml emlx mbox msg pst ost dbx nsf vcf ics");
        Add(FileCategory.Database, "db sqlite sqlite3 db3 mdb accdb dbf frm ibd myd kdbx kdb sdf ldf mdf");
        Add(FileCategory.Executable, "exe dll sys msi ocx scr com cpl drv efi elf so dylib apk jar class dex bat cmd ps1 vbs");
        return d;
    }

    public static FileCategory FromExtension(string ext) =>
        ext.Length > 0 && Map.TryGetValue(ext.TrimStart('.'), out var c) ? c : FileCategory.Other;

    public static FileCategory FromName(string name)
    {
        int i = name.LastIndexOf('.');
        return i > 0 && i < name.Length - 1 ? FromExtension(name[(i + 1)..]) : FileCategory.Other;
    }

    public static string CategoryName(FileCategory c) => c switch
    {
        FileCategory.Folder => "Folders", FileCategory.Image => "Images", FileCategory.Video => "Videos",
        FileCategory.Audio => "Audio", FileCategory.Document => "Documents", FileCategory.Archive => "Archives",
        FileCategory.Email => "Email", FileCategory.Database => "Databases", FileCategory.Executable => "Programs",
        FileCategory.Text => "Text & code", _ => "Other files",
    };
}

public static class Fmt
{
    static readonly string[] Units = { "B", "KB", "MB", "GB", "TB", "PB" };

    public static string Size(long bytes)
    {
        if (bytes < 0) return "?";
        if (bytes < 1024) return $"{bytes} B";
        double v = bytes; int i = 0;
        while (v >= 1024 && i < Units.Length - 1) { v /= 1024; i++; }
        return v < 10 ? $"{v:0.##} {Units[i]}" : v < 100 ? $"{v:0.#} {Units[i]}" : $"{v:0} {Units[i]}";
    }

    public static string Rate(double bytesPerSecond) => bytesPerSecond <= 0 ? "—" : Size((long)bytesPerSecond) + "/s";

    public static string Duration(TimeSpan t)
    {
        if (t < TimeSpan.Zero || t.TotalDays > 99) return "—";
        if (t.TotalHours >= 1) return $"{(int)t.TotalHours}h {t.Minutes:D2}m";
        if (t.TotalMinutes >= 1) return $"{t.Minutes}m {t.Seconds:D2}s";
        return $"{Math.Max(0, t.Seconds)}s";
    }

    /// <summary>Parses "1500", "10KB", "1.5 MB", "2g" (binary units). False if invalid.</summary>
    public static bool TryParseSize(string? text, out long bytes)
    {
        bytes = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var s = text.Trim().ToUpperInvariant().Replace(" ", "");
        long mul = 1;
        if (s.EndsWith("B")) s = s[..^1];
        if (s.Length == 0) return false;
        switch (s[^1]) { case 'K': mul = 1L << 10; s = s[..^1]; break; case 'M': mul = 1L << 20; s = s[..^1]; break; case 'G': mul = 1L << 30; s = s[..^1]; break; case 'T': mul = 1L << 40; s = s[..^1]; break; }
        if (!double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) || v < 0) return false;
        bytes = (long)(v * mul);
        return true;
    }
}
