# OpenSalvage — architecture, rules and public API index

OpenSalvage is a free, unlimited data recovery tool for Windows (no size limits, no file-type limits).
It reads a damaged/formatted/deleted-from drive (physical disk, volume, or disk image file) and copies found
files to a DIFFERENT location chosen by the user. .NET 10, C#, WinForms, no NuGet packages (BCL only).

```
OpenSalvage.slnx
src/OpenSalvage.Core/      class library (all logic)          namespace root OpenSalvage.Core
  Models.cs                SHARED CONTRACTS (do not edit)    OpenSalvage.Core
  Scanning/ScanSession.cs  SHARED result store (do not edit) OpenSalvage.Core
  IO/ Partitions/ Imaging/ M1    FileSystems/Ntfs/ M2    FileSystems/Fat/ M3
  Carving/ M4               Scanning/ M5                       Recovery/ M6
src/OpenSalvage.Cli/       console tool (M6)                  OpenSalvage.Cli
src/OpenSalvage/           WinForms GUI (M7 main window, M8 panels/dialogs)   OpenSalvage
docs/M1..M8-*.md           detailed module specs
```

## Golden rules (every module)
1. NEVER write to the source device. Sources are only accessed through `IDiskReader.Read`. Devices are opened
   with GENERIC_READ only. Recovered files/images are written only to a user-chosen destination that is not on the source disk.
   Single exception: M9 (`docs/M9-restore-table.md`) — the explicit, user-confirmed "Restore partition table" writes only the
   partition-table sectors, through `SectorTarget` (the only writer), after a verified backup, with rollback and Undo.
2. Never crash on corrupt data. Everything read from disk may be garbage (deleted, half-overwritten). Bounds-check
   every offset/length before use; cap every allocation derived from on-disk values (e.g. never allocate > 64 MiB
   for metadata because a header says so); catch exceptions per record/entry, skip it, continue. Guard every
   loop that follows on-disk links (cluster chains, parent chains, EBR chains, directory recursion) with
   visited-sets or hard iteration caps.
3. Performance: large sequential reads (≥ 1 MiB) for bulk data; `Span<byte>` + `System.Buffers.Binary.BinaryPrimitives`
   for parsing; no LINQ or per-byte allocations in hot loops; reuse buffers. Must handle disks of several TB and
   millions of files (memory per item small).
4. Long-running work calls `ctl.Checkpoint()` at least every ~50 ms (it blocks while paused and throws
   `OperationCanceledException` when cancelled — let that exception propagate, never swallow it) and keeps
   `status.Phase/Done/Total` updated. `DeviceLostException` must also propagate.
5. Do NOT edit `Models.cs` or `Scanning/ScanSession.cs`. Use only the public APIs listed below to talk to other
   modules (they are being written in parallel against this exact list). Private/internal helper types must be
   nested or carry a module prefix (`Ntfs*`, `Fat*`, `ExFat*`, `Carve*`, `Scan*`, `Recovery*`, `Io*`, `Ui*`) so
   names never collide across modules.
6. Nullable reference types and implicit usings are enabled; target `net10.0-windows`; C# latest. Core may use
   `unsafe`, but prefer spans. On-disk integers are little-endian unless a format says otherwise.
7. Timestamps are stored as UTC ticks (`TimeUtil.FromFileTime`, `TimeUtil.FromDos`). Sizes via `Fmt.Size`.

## Item model (see Models.cs)
`RecoveredItem` = one file or folder. Tree via `ParentId` (-1 = top-level). Data location = `Runs` (absolute device
byte offsets, logical order, sparse runs read as zeros) or `ResidentData`. `Size` = logical size; reading stops at
Size; bytes at/after `ValidLength` (if ≥ 0) read as zeros; if runs are shorter than Size the rest reads as zeros.
`Compression = Lznt1` means NTFS-compressed data (see M6 ItemReader). Top-level roots are virtual folders created
by the scan engine ("Partition 1: NTFS …", "Carved files (raw scan)", "Lost files – old MFT records (…)").
`ScanSession` is the thread-safe store/sink; the UI drains new items with `DrainNew`. Items may arrive before their parent.

## Public API index (exact signatures — implement/consume exactly these)

### M1 — IO, partitions, imaging
```csharp
namespace OpenSalvage.Core.IO;
public sealed class DiskReader : IDiskReader {
    public static DiskReader Open(string path);                 // "\\.\PhysicalDriveN", "\\.\X:" or an image file path
    public string Path { get; } public long Length { get; } public int SectorSize { get; } public bool IsDevice { get; }
    public int Read(long offset, Span<byte> buffer);
    public long BadSectorCount { get; }
    public IReadOnlyList<(long Offset, long Length)> BadRanges { get; }  // snapshot copy
    public void Dispose();
}
public static class DeviceEnumerator {
    public static bool IsElevated();
    public static List<DeviceInfo> GetPhysicalDisks();
    public static List<DeviceInfo> GetVolumes();
    public static DeviceInfo DescribeImageFile(string path);
}
public static class DeviceGuard {
    public static int GetDiskNumberForDevice(string devicePath);     // -1 unknown / image file
    public static int GetDiskNumberForPath(string fileOrFolderPath); // -1 unknown
    public static bool IsSameDisk(string destinationPath, string sourcePath);
}
namespace OpenSalvage.Core.Partitions;
public static class PartitionReader { public static List<PartitionInfo> Read(IDiskReader disk); }
public static class FsDetector {
    public static BootSectorInfo? ParseBootSector(ReadOnlySpan<byte> sector);
    public static BootSectorInfo? Probe(IDiskReader disk, long offset);
}
public static class LostPartitionProbe {
    public static List<PartitionInfo> Probe(IDiskReader disk, IReadOnlyList<PartitionInfo> known, OperationControl? ctl = null);
}
namespace OpenSalvage.Core.Imaging;
public static class DiskImager {
    public static void CreateImage(IDiskReader source, string destinationPath, long start, long length, bool resume,
                                   OperationControl ctl, OperationStatus status);
}
```
### M2 — NTFS
```csharp
namespace OpenSalvage.Core.FileSystems.Ntfs;
public sealed class NtfsVolume : IFileSystemVolume {
    public static NtfsVolume? TryOpen(IDiskReader disk, long partitionOffset, BootSectorInfo? boot = null);
    public int MftRecordSize { get; }
    public IReadOnlyList<(long Offset, long Length)> MftExtents { get; }   // absolute device byte ranges of the live $MFT
    // + IFileSystemVolume members
    public static void EmitOrphans(IDiskReader disk, IReadOnlyList<PendingMftRecord> records, long partitionOffset,
        long partitionLength, int clusterSize, IScanSink sink, long rootId, int volumeIndex, OperationControl ctl, OperationStatus status);
}
public static class MftRecordParser {
    public static int GetRecordSize(ReadOnlySpan<byte> header);   // 1024/2048/4096 from a "FILE" header, else 0
    public static MftRecordInfo? Parse(ReadOnlySpan<byte> record); // record.Length == GetRecordSize(...); fixups applied on a copy
}
public static class Lznt1 { public static int Decompress(ReadOnlySpan<byte> input, Span<byte> output); } // returns bytes written
```
### M3 — FAT12/16/32 and exFAT
```csharp
namespace OpenSalvage.Core.FileSystems.Fat;
public sealed class FatVolume : IFileSystemVolume   { public static FatVolume?   TryOpen(IDiskReader disk, long partitionOffset, BootSectorInfo? boot = null); }
public sealed class ExFatVolume : IFileSystemVolume { public static ExFatVolume? TryOpen(IDiskReader disk, long partitionOffset, BootSectorInfo? boot = null); }
```
### M4 — Carving
```csharp
namespace OpenSalvage.Core.Carving;
public sealed record CarveHit(string Extension, string Description, FileCategory Category, long Size, bool SizeIsExact, DateTime? TimestampUtc = null);
public sealed record CarveTypeInfo(string Extension, string Description, FileCategory Category);
public sealed class Carver {
    public Carver(IDiskReader disk, IReadOnlySet<string>? enabledExtensions = null);   // null = all types
    public static IReadOnlyList<CarveTypeInfo> SupportedTypes { get; }
    public CarveHit? TryCarve(long devicePos, ReadOnlySpan<byte> head);
}
```
### M5 — Scan engine and sessions
```csharp
namespace OpenSalvage.Core.Scanning;
public static class FileSystemFactory { public static IFileSystemVolume? TryOpen(IDiskReader disk, long offset, BootSectorInfo? boot = null); }
public sealed class ScanEngine {
    public ScanEngine(IDiskReader disk, ScanSession session);
    public void QuickScan(ScanOptions options, OperationControl ctl, OperationStatus status);
    public void DeepScan(ScanOptions options, OperationControl ctl, OperationStatus status);
}
public static class SessionStore {
    public const string FileExtension = ".ossession";
    public static void Save(ScanSession session, string path, OperationStatus? status = null);
    public static ScanSession Load(string path, OperationStatus? status = null);
}
```
### M6 — Recovery, quality, export, CLI
```csharp
namespace OpenSalvage.Core.Recovery;
public static class ItemReader {
    public static Stream Open(IDiskReader disk, RecoveredItem item);              // read-only, seekable, Length = item.Size
    public static byte[] ReadHead(IDiskReader disk, RecoveredItem item, int maxBytes);
}
public sealed class RecoveryEngine {
    public RecoveryEngine(IDiskReader disk, ScanSession session);
    public RecoveryResult Recover(IReadOnlyList<RecoveredItem> files, RecoveryOptions options, OperationControl ctl, OperationStatus status);
}
public static class QualityChecker {
    public static Recoverability Check(IDiskReader disk, RecoveredItem item);
    public static void CheckMany(IDiskReader disk, IReadOnlyList<RecoveredItem> items, OperationControl ctl, OperationStatus status);
}
public static class FileNameSanitizer { public static string Sanitize(string name); }
public static class CsvExporter { public static void Export(ScanSession session, IEnumerable<RecoveredItem> items, string path); }
```
### M8 — GUI panels/dialogs (namespace OpenSalvage, used by M7)
```csharp
public sealed class PreviewPanel : UserControl { public void ShowItem(IDiskReader? disk, RecoveredItem? item, string? fullPath); public void Clear(); }
public sealed class RecoverDialog : Form { public RecoverDialog(int fileCount, long totalBytes, string sourcePath); public RecoveryOptions Options { get; } }
public sealed class ImagingDialog : Form { public ImagingDialog(string sourcePath, string sourceDescription); public string? CreatedImagePath { get; } }
public sealed class CarveTypesDialog : Form { public CarveTypesDialog(IReadOnlySet<string>? current); public HashSet<string>? Selected { get; } } // null = all
public static class HelpForm { public static void ShowTips(IWin32Window? owner); public static void ShowAbout(IWin32Window? owner); }
```
