# M8 — Preview panel and dialogs (namespace OpenSalvage, project src/OpenSalvage)
Files (yours only): `src/OpenSalvage/{PreviewPanel.cs, UiHexView.cs, RecoverDialog.cs, ImagingDialog.cs, CarveTypesDialog.cs, HelpForm.cs}`.
Code-only WinForms (no designer files/.resx), Segoe UI 9pt, AutoScaleMode.Dpi, Dock/Anchor/TableLayoutPanel layouts that work at
100–200% scaling. Public signatures exactly as in SPEC.md (M8 section). Never block the UI thread with disk reads.

## PreviewPanel : UserControl
- `ShowItem(disk, item, fullPath)`: cancel any previous load (CancellationTokenSource per call), show "Loading preview…" with a
  marquee ProgressBar, load on a background Task using `ItemReader.Open(disk, item)` / `ItemReader.ReadHead`, then marshal results
  with BeginInvoke (ignore results of superseded calls; guard against disposed control). `Clear()` / item null / folder → show
  folder info or "Select a file to preview".
- TabControl: "Preview" | "Hex" | "Details".
  - Preview: images (jpg jpeg png gif bmp tif tiff ico wmf emf) ≤ 64 MiB → decode with `Image.FromStream` from a MemoryStream copy
    (catch → "This image cannot be displayed — the data is probably damaged or overwritten. Check the Hex tab."), PictureBox
    SizeMode Zoom (dispose previous images). Text (FileCategory.Text, or the first 4 KiB look like UTF-8/UTF-16 text): show the
    first 256 KiB in a read-only monospace TextBox (detect BOM/UTF-16). Others: friendly message + type description.
  - Banner (top of the panel, red/amber) when the first 64 KiB are all zeros: "The data of this file reads as all zeros. It was most
    likely erased (TRIM on SSDs, or wiped). Recovery will produce an empty file." Also show Quality with plain-language meaning.
  - Hex (UiHexView): owner-drawn, double-buffered virtual hex viewer over a seekable Stream (ItemReader.Open): offset | 16 hex
    bytes | ASCII, vertical scrollbar over the whole file (scroll math in 64-bit lines, scrollbar mapped proportionally when lines
    exceed int range), pages of 64 KiB loaded on demand with a small cache, keyboard/mouse-wheel scrolling, monospace font (Consolas).
    Read errors show "??". The stream is owned by the view; dispose on change.
  - Details: two-column read-only ListView or DataGridView: Name, Full path, Size (bytes + human), Status (deleted/existing/carved/lost),
    Quality (+ meaning), Source, Created, Modified (local time), Category, Extension, First offset (hex + LBA), Data runs (count and the
    first 20 as "offset +length", sparse marked), Resident (yes/no), Compression, Note.
## RecoverDialog : Form (modal, FixedDialog, centered on parent)
- Shows "Recover N files (size)". Destination folder TextBox + Browse (FolderBrowserDialog, UseDescriptionForTitle). Default = last
  used destination (static) or empty. Options: Keep original folder structure ✔, Restore original timestamps ✔, Skip files that are
  completely empty (zero-filled) ☐, Write a recovery report (CSV) ✔, If a file already exists: [Rename (keep both) | Overwrite | Skip].
- Live validation (on text change, debounced): folder must be a rooted local path; `DeviceGuard.IsSameDisk(folder, sourcePath)` →
  red text "This folder is on the drive you are recovering from. Saving there can overwrite the very files you want back. Choose a
  folder on a different drive (e.g. an external disk)." and OK disabled; free space of the destination drive (DriveInfo) shown;
  less than needed → amber warning (OK still allowed). Folder is created if missing (on OK). `Options` returns RecoveryOptions.
## ImagingDialog : Form
- Purpose text: "Creates an exact sector-by-sector copy of the source. Recommended for failing drives: scan the image instead of the
  drive." Destination .img (SaveFileDialog), "Resume" checkbox auto-enabled when the file exists, Start / Pause-Resume / Cancel /
  Close buttons, progress bar, done/total, speed, ETA, bad sectors, elapsed. Opens its OWN `DiskReader.Open(sourcePath)` and runs
  `DiskImager.CreateImage(reader, dest, 0, reader.Length, resume, ctl, status)` in Task.Run; Timer 250 ms updates; errors shown
  inline; closing while running → confirm + cancel. Success → "Open this image for scanning" button sets CreatedImagePath and
  DialogResult.OK. Free-space check before starting (DriveInfo) with a clear error.
## CarveTypesDialog : Form
- Checked tree (TreeView with checkboxes) of Carver.SupportedTypes grouped by category (FileTypes.CategoryName), "ext — description"
  leaves, category nodes check/uncheck all children; buttons All / None / OK / Cancel; search box filtering leaves. `Selected` = null
  when everything is checked, else the set of checked extensions (non-empty; OK disabled if nothing checked).
## HelpForm (static class with two methods)
- `ShowTips(owner)`: a resizable form with a read-only RichTextBox (or formatted TextBox) of practical guidance, written in plain
  language: stop using the drive immediately; never install or save anything to it; SSDs: TRIM may erase deleted data instantly when
  the drive is connected to a PC with TRIM enabled — connecting through many USB adapters does not pass TRIM, which is why data often
  survives; do not "initialize" or format the disk if Windows asks; Quick scan vs Deep scan (what each finds, deep = names lost,
  carved files named by position); "lost partition" recovery after a partition was deleted/cleaned; recovering after a quick format
  (old MFT records); failing drives: create a disk image first; what Quality values mean; preview before recovering; save to a
  different drive; recovered files that do not open are probably overwritten/fragmented; how to resume a long deep scan (pause, save
  session, load later).
- `ShowAbout(owner)`: name, version (Application.ProductVersion), "Free and unlimited — no size or file-type limits. Read-only access to
  the drive being recovered.", supported file systems (NTFS, FAT12/16/32, exFAT) and carving type count (Carver.SupportedTypes.Count).
