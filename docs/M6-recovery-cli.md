# M6 — Recovery, quality, export, CLI
Files (yours only): `src/OpenSalvage.Core/Recovery/{ItemReader.cs, RecoveryEngine.cs, QualityChecker.cs, FileNameSanitizer.cs, CsvExporter.cs}`
(namespace OpenSalvage.Core.Recovery) and `src/OpenSalvage.Cli/Program.cs` (namespace OpenSalvage.Cli).

## ItemReader.Open(disk, item) → Stream
Read-only, seekable (CanSeek true, Length = item.Size, Position settable; Write/SetLength throw NotSupportedException).
- ResidentData != null → bytes of ResidentData (truncate/zero-pad to Size).
- Compression None: logical byte i maps into Runs in order; sparse runs → zeros; beyond the total run length → zeros; bytes at or
  after ValidLength (when ValidLength ≥ 0) → zeros. Reads call disk.Read on the mapped device ranges (one call per run piece).
- Compression Lznt1: unit = CompressionUnitBytes (fallback 65536). For compression unit k covering logical [k·unit, (k+1)·unit):
  take the run pieces covering that range; all sparse → zeros; no sparse part → stored raw; otherwise concatenate the non-sparse
  bytes and `Lznt1.Decompress` them into a unit-sized buffer (zero-fill what is not produced). Cache the last decoded unit.
  Then apply the ValidLength/Size rules.
- `ReadHead(disk, item, maxBytes)` = first min(maxBytes, Size) bytes (never throws for damaged data: zero-filled by the reader).

## FileNameSanitizer.Sanitize(name)
Replace chars from Path.GetInvalidFileNameChars() and control chars with '_'; trim trailing spaces/dots; reserved device names
(CON, PRN, AUX, NUL, COM1-9, LPT1-9, with or without extension) → prefix '_'; empty → "unnamed"; cap to 200 UTF-16 chars
keeping the extension.

## RecoveryEngine.Recover(files, options, ctl, status)
- Refuse (InvalidOperationException with a clear message) when options.DestinationFolder is empty or
  `DeviceGuard.IsSameDisk(options.DestinationFolder, disk.Path)`.
- Only non-directory items. Order by FirstDataOffset (ascending, −1 last) to minimise seeking.
  `status.SetPhase("Recovering files", totalBytes)`, ItemsTotal = count; per file ItemsDone++, Done += bytes, Detail = name.
- Target path: KeepFolderStructure → DestinationFolder + sanitized names of session.GetChain(item) (all ancestors including the
  top-level root, then the file); else DestinationFolder + sanitized file name. Create directories as needed.
  Existing target: Rename → "name (1).ext", "name (2).ext", …; Overwrite; Skip (count Skipped).
- Copy with ItemReader.Open in 1 MiB blocks into a FileStream (FileMode.CreateNew/Create, FileShare.None), ctl.Checkpoint() per
  block. Track whether every byte was zero → ZeroFilled++ (if options.SkipZeroFilled delete the file and count Skipped instead).
  Bad sectors during the copy (disk.BadSectorCount delta) → note in report. On OperationCanceledException: close & delete the
  partial file, mark result.Cancelled, write the report, return the result (do not throw). Per-file IO errors: Failed++, record the
  error, continue. Disk-full (HResult 0x80070070 / 0x80070027) → stop with a clear error. DeviceLostException → stop, report, rethrow.
- RestoreTimestamps → File.SetCreationTimeUtc / SetLastWriteTimeUtc when known (ignore failures).
- WriteReport → CSV "OpenSalvage-report-yyyyMMdd-HHmmss.csv" in DestinationFolder: Status, OriginalPath, SavedAs, Size, Deleted,
  Source, Quality, Note (RFC 4180 quoting, UTF-8 with BOM). result.ReportPath.

## QualityChecker
- `Check(disk, item)`: directory → item.Quality. Size 0 → Good. No ResidentData and no Runs → NoData. Read the head (≤ 64 KiB):
  all zero → Zeroed. If the extension has a known signature and the head does not match it → Poor. Known signatures: jpg/jpeg FF D8 FF,
  png 89 50 4E 47, gif "GIF8", bmp "BM", tif/tiff "II*\0"/"MM\0*", pdf "%PDF", zip/docx/xlsx/pptx/odt/ods/odp/epub/jar/apk "PK\3\4",
  doc/xls/ppt/msg/msi D0 CF 11 E0, rar "Rar!", 7z 37 7A BC AF, gz 1F 8B, exe/dll/sys "MZ", mp3 "ID3" or FF Ex/FF Fx, wav/avi
  "RIFF", mp4/mov/m4a/3gp "ftyp"/"moov"/"mdat"/"wide"/"free" at 4, mkv/webm 1A 45 DF A3, flac "fLaC", ogg "OggS", sqlite
  "SQLite format 3", psd "8BPS", rtf "{\rtf", wmv/wma 30 26 B2 75. Otherwise keep the existing quality, or Good if it was Unknown.
- `CheckMany`: sets item.Quality for each with progress ("Checking recoverability", Unit "files"), Checkpoint per item.

## CsvExporter.Export(session, items, path)
Columns: Path, Name, Size, Deleted, Source, Quality, Category, Created (UTC ISO), Modified (UTC ISO), FirstOffset, Note.

## CLI (OpenSalvageCli.exe) — used for automated tests and by power users
```
OpenSalvageCli list
OpenSalvageCli scan    <source> [--deep] [--no-carve] [--range <start>-<end>] [--csv <file>] [--save <session>]
OpenSalvageCli recover <source> --out <dir> [--deep] [--no-carve] [--deleted-only] [--include <glob;glob>] [--types jpg,png]
                                [--flat] [--load <session>] [--skip-zero]
OpenSalvageCli image   <source> <dest.img> [--resume]
```
<source> = image path, `\\.\PhysicalDriveN` or `\\.\X:`. Progress: one line on stderr refreshed every 0.5 s ("phase 45.2% 120 MB/s
ETA 3m"), summary on stdout: per partition, counts (files, deleted, carved, by source), then for `scan` a listing when no --csv
(path<TAB>size<TAB>D/E<TAB>source<TAB>quality). Ctrl+C → ctl.Cancel() (graceful; second Ctrl+C exits). Status log lines printed as
they arrive. Exit code 0 success, 1 error (message on stderr), 2 bad arguments (print usage). `recover` applies the filters to files
and runs RecoveryEngine (KeepFolderStructure unless --flat) and prints the result + report path.
