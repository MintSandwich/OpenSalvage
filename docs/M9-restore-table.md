# M9 — Restore partition table ("undo diskpart clean")

`diskpart clean` only zeroes the first and last 1 MiB of a disk (MBR/GPT gone); the partitions and their files are intact.
Writing a correct new partition table that points at the partitions OpenSalvage found makes Windows mount them again with
all files in place. **This is the only feature that writes to a source.** Everything else in the app stays read-only.
It must be impossible to write anything except the planned partition-table sectors, and every write must be undoable.

## What is written (nothing else, ever)

Disk length `L` = usable bytes exactly as `DiskReader.Length` (fixed-VHD footer excluded), sector size `S` (device: logical
sector size from geometry; image file: 512). `N = L / S` (refuse if `L % S != 0` or `N < 4096`).

**GPT** (UEFI 2.x, little-endian). `E = 128*128 / S` entry-array sectors (32 for 512, 4 for 4096).
- LBA 0: protective MBR in bytes 0..511: all zero except partition record 1 at 446: boot 0x00, start CHS 00 02 00, type 0xEE,
  end CHS FF FF FF, StartingLBA = 1, SizeInLBA = min(N-1, 0xFFFFFFFF); 0x55 0xAA at 510. Rest of the sector (S > 512) zero.
- LBA 1: primary header; LBA 2..1+E: primary entries; LBA N-1-E..N-2: backup entries; LBA N-1: backup header.
- Header (92 bytes, rest of the sector zero): "EFI PART", revision 0x00010000, size 92, HeaderCRC32 (CRC of the 92 bytes with
  the field zeroed), reserved 0, MyLBA, AlternateLBA, FirstUsableLBA = 2+E, LastUsableLBA = N-2-E, DiskGUID,
  PartitionEntryLBA (2 primary / N-1-E backup), 128 entries, entry size 128, PartitionEntryArrayCRC32 (over all 16384 bytes).
  Backup header: MyLBA = N-1, AlternateLBA = 1, own CRC.
- Entry (128 bytes): type GUID, unique GUID (new random), StartingLBA, EndingLBA (inclusive), attributes, name (36 UTF-16LE
  chars, zero padded). GUIDs in on-disk mixed-endian layout = `Guid.ToByteArray()`.
- Types: Basic data EBD0A0A2-B9E5-4433-87C0-68B6B72699C7 (attr 0, name "Basic data partition"); EFI system
  C12A7328-F81F-11D2-BA4B-00A0C93EC93B (attr 0, "EFI system partition"); Windows recovery DE94BBA4-06D1-4D40-A16A-BFD50179D6AC
  (attr 0x8000000000000001, "Basic data partition").
- CRC32 = IEEE (reflected poly 0xEDB88320, init 0xFFFFFFFF, final xor 0xFFFFFFFF). New helper in Core; leave
  PartitionReader's private CRC untouched (it is the independent check of what we write).

**MBR**: LBA 0 only. Bytes 0..439 zero (no boot code), 440..443 random non-zero disk signature, 444..445 zero, up to 4
primary records (boot 0x00; CHS from 255 heads/63 sectors when cylinder < 1024 else FE FF FF; type by file system:
NTFS/exFAT 0x07, FAT32 0x0C, FAT16 0x0E, FAT12 0x01; EFI type 0xEF; recovery 0x27), 0x55AA. Start LBA and count must fit in
uint32. No extended/logical partitions (would write inside the disk). For S > 512 the rest of LBA 0 keeps its current bytes.

**Write order** (a crash mid-way never leaves a half-valid table): GPT = backup entries, backup header, primary entries,
primary header, protective MBR last. MBR = the single sector. Undo writes the original bytes back in the reverse order
(LBA 0 first, so the disk turns RAW immediately).

## Rules (enforced in Core; the UI only mirrors them). LBA 0 counts as an empty table only if all zero, or 55AA with no partition entries (boot code alone is fine), or exactly one protective 0xEE entry; anything else needs force. An MBR partition whose end LBA exceeds 32 bits is refused. The CLI ignores Ctrl+C / Ctrl+Break while writing.

1. Target = physical disk (`\\.\PhysicalDriveN`) or image file. Never a volume path (`\\.\X:`, `\\?\Volume{…}`).
2. The current table (`PartitionReader.Read`) must contain no partition except "Microsoft reserved" ones. "Whole device"
   (a file system at LBA 0) is refused: writing LBA 0 would destroy it. A read error is refused.
3. Entries: only supported file systems (NTFS, FAT12/16/32, exFAT); Offset % S == 0; Length rounded UP to S; sorted;
   no overlaps; inside [FirstUsableLBA, LastUsableLBA] (GPT) or [LBA 1, N) (MBR); <= 128 (GPT) / <= 4 (MBR).
   Never shrink an entry below the file system size. A violation gives a plain-language reason, never a silent fix.
4. Style suggestion: GPT unless an entry violates the GPT area but fits MBR. GPT is required for > 4 entries, any LBA
   beyond uint32, or an EFI-type entry.
5. Target sectors: count those not all-zero (`NonEmptyTargetSectors`). If non-zero and the target does not hold a
   recognised MBR/GPT with no data partitions (e.g. after Windows' "Initialize disk"), the plan `RequiresForce`.
6. `BuildPlan` stores SHA-256 of the current bytes of every write range; `Apply` re-reads them and aborts if they changed.
7. Backup file: must not be the target file, and must not be on the target physical disk (`DeviceGuard.IsSameDisk`).
8. SuggestType: Basic data by default (always for NTFS/exFAT). EFI system only for a FAT12/16/32 entry <= 1 GiB whose root
   directory has a directory entry named `EFI` (read the root cluster via the BPB; 8.3 name "EFI        ", attr 0x10).

## Apply sequence (`PartitionTableRestorer.Apply`)

1. Validate plan + backup path; open the target read+write (device: CreateFile GENERIC_READ|GENERIC_WRITE, share
   read|write, FILE_FLAG_WRITE_THROUGH, sector-aligned buffers; image: FileStream ReadWrite, share ReadWrite, WriteThrough).
   Re-check `L` and `S` equal the plan; re-read target ranges and compare with `BeforeSha256`; re-check rule 2.
2. Write the backup file (temp name in the same folder, flush, re-read and verify its SHA-256, then rename) **before any
   write to the target**, plus a plain-text `<backup>.osptbak.txt` next to it (created with CreateNew, never overwrites; a failure to write it is only logged) describing the target, entries and how to undo. The backup name must end in `.osptbak`.
3. Write the planned sectors in write order; FlushFileBuffers.
4. Verify: read back every range (must equal planned bytes); then `PartitionReader.Read` on a fresh `DiskReader` must return
   exactly the planned entries (offset and length). On any failure: roll back (write the original bytes back in reverse
   order, flush, verify), `RolledBack = true`, Success = false. The rollback result is judged only by the read-back: if every attempted range reads back as its original bytes the rollback counts as successful even when a write call threw (e.g. a write-protected disk that never changed). If it does not, say so and give the backup path.
5. Device only: `IOCTL_DISK_UPDATE_PROPERTIES` (0x00070140) so Windows re-reads the table (`WindowsNotified`).

`Undo(backupPath, targetPath)`: verify the backup (magic, SHA-256, L, S equal the target); the target's current bytes must
be, per range, either the bytes that were written or the original bytes (a mix is what a crash, a failed rollback or an interrupted undo leaves, and is undone without force; any other content is refused with `NeedsForce` unless `force`; the GUI then asks for confirmation and retries with force); write the original bytes back (reverse order), verify,
notify Windows. Undo also refuses volume paths. A repeat Undo (target already holds the original bytes) is refused
(`Refused`, exit 2, nothing written), never a silent success.

## Backup file `.osptbak` (binary, little-endian)

"OSPTBAK1" (8 bytes), int32 version = 1, int64 created UTC ticks, string target path, int64 L, int32 S, string style,
int32 entry count + per entry (int64 offset, int64 length, int32 FsType, string label, int32 RestorePartType),
int32 range count + per range (int64 offset, int32 length, original bytes, written bytes), then SHA-256 (32 bytes) of all
preceding bytes. Strings = int32 byte length + UTF-8.

## Public API (namespace `OpenSalvage.Core.Partitions`)

```csharp
public enum TableStyle { Gpt, Mbr }
public enum RestorePartType { BasicData, EfiSystem, Recovery }
public sealed class RestoreEntry { public long Offset; public long Length; public FsType FileSystem; public string? Label;
    public RestorePartType Type = RestorePartType.BasicData; public static RestoreEntry From(PartitionInfo p); }
public sealed class PlannedWrite { public long Offset; public byte[] Data = Array.Empty<byte>(); public string What = ""; }
public sealed class RestorePlan {
    public string TargetPath = ""; public bool IsDevice; public long DiskLength; public int SectorSize; public TableStyle Style;
    public Guid DiskGuid; public uint MbrSignature; public List<RestoreEntry> Entries = new(); public List<PlannedWrite> Writes = new();
    public long TotalBytes { get; } public int NonEmptyTargetSectors; public bool ExistingTableRecognized;
    public bool RequiresForce { get; } public byte[] BeforeSha256 = Array.Empty<byte>(); public List<string> Warnings = new();
    public string Describe(); }   // plain-language multi-line summary: entries, style, byte/sector ranges written
public static class PartitionTableWriter {
    public static readonly Guid BasicDataType, EfiSystemType, RecoveryType, MsReservedType;
    public static List<PartitionInfo> Candidates(IEnumerable<PartitionInfo> partitions);        // supported FS, dedupe by offset, sorted
    public static List<PartitionInfo> DefaultSelection(IReadOnlyList<PartitionInfo> candidates); // greedy non-overlapping by offset
    public static RestorePartType SuggestType(IDiskReader disk, PartitionInfo p);
    public static TableStyle SuggestStyle(long diskLength, int sectorSize, IReadOnlyList<RestoreEntry> entries);
    public static string? Validate(long diskLength, int sectorSize, TableStyle style, IReadOnlyList<RestoreEntry> entries);
    public static RestorePlan BuildPlan(IDiskReader disk, TableStyle style, IReadOnlyList<RestoreEntry> entries,
        Guid? diskGuid = null, uint? mbrSignature = null); }  // throws InvalidOperationException(plain-language) when refused
public sealed class RestoreResult { public bool Success; public bool RolledBack; public bool WindowsNotified; public bool Refused; // Refused = a rule said no, nothing written
    public string Message = ""; public List<string> Log = new(); }
public sealed class TableBackupInfo { public string TargetPath = ""; public long DiskLength; public int SectorSize;
    public string Style = ""; public DateTime CreatedUtc; public List<RestoreEntry> Entries = new();
    public List<(long Offset, int Length)> Ranges = new(); }
public static class PartitionTableRestorer {
    public const string BackupExtension = ".osptbak";
    public static string SuggestBackupPath(string targetPath);   // Documents\OpenSalvage\partition-table-backup-<name>-<yyyyMMdd-HHmmss>.osptbak
    public static string? CheckBackupPath(string backupPath, string targetPath);
    public static RestoreResult Apply(RestorePlan plan, string backupPath, bool force = false, OperationStatus? status = null);
    public static TableBackupInfo ReadBackup(string backupPath);  // throws InvalidDataException when damaged
    public static RestoreResult Undo(string backupPath, string targetPath, bool force = false, OperationStatus? status = null); }
```
Also: `DiskReader.InvalidateCache()` (public; clears the LRU cache so the GUI sees the new table).

## CLI

```
OpenSalvageCli restore-table <source> --backup <file> [--load <session>] [--gpt|--mbr] [--select 1,2] [--type 1=efi,2=basic] [--yes] [--force]
OpenSalvageCli undo-table <source> --backup <file> [--yes] [--force]
```
Candidates = lost partitions from PartitionReader + LostPartitionProbe (or from a saved session with `--load`), numbered
1.. in offset order. Without `--yes` it only prints the plan (dry run, nothing written). Exit codes: 0 ok / dry run,
1 failed (rolled back or not), 2 refused (rules, validation, missing --force).

## GUI

Tools menu: "Restore partition table (undo clean)…" and "Undo a partition-table restore…" (enabled only with an open
physical-disk or image source and no operation running). The lost-partition banner gets a "Restore partition table…" button.
`RestoreTableDialog`: plain-language explanation; checked list of candidate partitions (file system, label, start, size,
type selectable); GPT (recommended) / MBR; live validation message; backup file path + Browse; summary of exactly what is
written ("34 sectors at the start and 33 at the end, about 33 KB; nothing inside your partitions is changed"); warnings;
a required checkbox "I have copied my most important files elsewhere (recommended first: on an SSD, files that were
deleted before the clean can be erased once Windows mounts the drive)"; an extra checkbox when `RequiresForce`; final Yes/No
confirmation. Runs on a background task; other operations are blocked meanwhile. Restore is refused while the lost-partition search is still running (the list would be incomplete). The dialog and the final confirmation say: if Windows asks to format or repair the drive, click Cancel. Afterwards: invalidate the reader cache,
re-read partitions, log, banner: restored, "if Windows offers to format or repair the drive, click Cancel", how to undo.
