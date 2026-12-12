# OpenSalvage — free, unlimited file recovery for Windows

No size limits, no file-type limits, no "pay to continue" pop-ups.

## Download
Get **OpenSalvage.exe** from the [latest release](https://github.com/MintSandwich/OpenSalvage/releases/latest). It is a single file: no install and no .NET runtime needed. Double-click it and approve the admin prompt (reading raw drives needs administrator rights).

- The exe is not code-signed, so Windows may show **"Windows protected your PC"**: click **More info → Run anyway**.
- `OpenSalvageCli.exe` on the same page is the optional command-line version.
- No warranty (see the license). It has been tested on simulated disks; always recover to a different drive.

## Golden rules
1. **Stop using the drive.** Don't copy, install or save anything to it. If Windows offers to *initialize* or *format* it, say **No**.
2. **Recover to a different drive.** The app only reads the source drive; the one exception is the optional partition-table restore below. It also blocks a destination that is on the same drive.
3. **For a clicking or failing drive, image it first.** Use Tools → Create disk image, then open the `.img` and scan that instead.

## Recovering files
1. **Source:** choose the physical disk, e.g. `Disk 1 — … — USB`. This is better than a drive letter because it also finds lost or deleted partitions.
2. **Quick Scan** (seconds to minutes): reads the file-system records (NTFS, FAT12/16/32, exFAT). Deleted files come back with their **real names and folders**, of any type and size.
3. **Deep Scan** (reads every sector, about the drive's read speed): use it when Quick Scan doesn't find enough. It:
   - finds lost partitions, including after a partition table was wiped ("cleaned") or deleted
   - reads leftover NTFS records after a **quick format**, which brings back names and folders
   - carves **114 file types** by content (photos, camera RAW, videos, audio, Office/PDF, archives, email, databases, programs…). Carved files are named by position, e.g. `file_0000123456.jpg`.
   - shows how much of the scanned area is all zeros. On SSDs that means TRIM already erased it.
4. **Browse and filter:** search names (`*.jpg`), filter by category, deleted/existing, size, date or quality. Click a file to preview it as an image, text or hex.
5. **Tick what you want:** single files, whole folders (this ticks everything inside), or use *Check all shown*.
6. **Recover Checked…:** pick a folder on another drive. You can keep the folder structure and original timestamps. A CSV report is written alongside the files.

**Pause, Resume and Stop** work for scans, recovery and imaging. **File → Save session** keeps the results, and an interrupted Deep Scan can continue later from where it stopped.

## Quality column
| Value | Meaning |
|---|---|
| Good | The data area hasn't been reused; the file should be intact |
| Partial / Overwritten | Some or all of its space now belongs to other files; expect damage |
| Zeroed | The data reads as all zeros (erased by SSD TRIM or a wipe); recovery gives an empty file |
| Poor | Damaged or suspicious, e.g. the header doesn't match the file type |
| Unknown | Not checked yet. Use *Tools → Check recoverability of checked files* |

## About SSDs
If the SSD was connected to a PC with TRIM enabled when the files were deleted or formatted, the drive may already have erased the data internally. No software can recover that. Through USB adapters TRIM is often not passed on, so data frequently survives. The Deep Scan's zero-percentage and the preview tell you quickly which case you're in.

## Command line (`OpenSalvageCli.exe`; run from an elevated terminal for physical drives)
```
OpenSalvageCli list
OpenSalvageCli scan    <source> [--deep] [--no-carve] [--csv list.csv] [--save s.ossession]
OpenSalvageCli recover <source> --out D:\Recovered [--deep] [--deleted-only] [--include "*.jpg;*.docx"] [--types jpg,png] [--flat]
OpenSalvageCli image   <source> E:\disk.img [--resume]
OpenSalvageCli restore-table <source> --backup D:\table.osptbak [--mbr] [--yes]   (see below)
OpenSalvageCli undo-table    <source> --backup D:\table.osptbak --yes
```
`<source>` is `\\.\PhysicalDrive1`, `\\.\E:` or an image file (`.img/.dd/.raw/.iso`, fixed `.vhd`).

## Disk shows as Unallocated / Not initialized (e.g. after diskpart clean)
- Cancel Windows' "Initialize disk" prompt; don't create volumes or format anything.
- In OpenSalvage pick the physical disk (run as administrator). Lost partitions are detected as soon as it is selected.
- Click Quick Scan to list the files with their names and folders. If no lost partition was found, run Deep Scan.
- Recover to a different drive.

## Undo diskpart clean: restore the partition table
- `OpenSalvageCli restore-table <source> --backup <file>` writes a new GPT (or `--mbr`) that points at the lost partitions OpenSalvage found, so Windows mounts them again with all files in place. Without `--yes` it only shows the plan.
- **Recover your important files first.** On an SSD, files that were deleted before the clean can be erased once Windows mounts the drive.
- This is the only feature that writes to a source, and only the partition-table sectors (start and end of the disk). Nothing inside your partitions is changed.
- A backup of the original sectors is saved and verified before anything is written (use a different drive); a failed write is rolled back automatically.
- Undo any time: `OpenSalvageCli undo-table <source> --backup <file> --yes`. The backup name must end in `.osptbak`.
- In the app: open the disk, run a Quick Scan, then use **Tools > Restore partition table (undo clean)…** or the green banner button. Tick the partitions, tick the "files copied" box, choose a backup location on a different drive and click **Restore**. Undo is under **Tools > Undo a partition-table restore…** using the `.osptbak` file.
- Works only on a physical disk or image file with an empty table, never on a drive letter. It refuses a disk that still has partitions.
- If Windows offers to format or repair the drive afterwards, click **Cancel**.

## Limits (honest)
- File names, folders and full fragmented files can only be recovered from NTFS, FAT or exFAT metadata. Carving recovers contiguous files only, without names.
- Deleted files on FAT/exFAT are assumed to be stored contiguously, which is usually true.
- ext4, APFS, HFS+ and ReFS are not browsed (carving still works on them). Locked BitLocker volumes and EFS-encrypted files can't be decrypted.
- Data erased by TRIM, or overwritten, is physically gone.

## Building from source
`dotnet build OpenSalvage.slnx -c Release` (.NET 10 SDK). Module specs are in `docs/`; test scripts are in `tests/` (the test images and data are generated by the `tests\make-*.ps1` scripts).

Single-file exe like the release: `dotnet publish src\OpenSalvage\OpenSalvage.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o dist`

## License
GPL-3.0 — see [LICENSE](LICENSE). Free to use, share and change; anyone who shares a modified version must share its source code under the same license.
