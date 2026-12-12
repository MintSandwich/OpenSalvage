# M7 — Main window (namespace OpenSalvage, project src/OpenSalvage)
Files (yours only): `src/OpenSalvage/{Program.cs, MainForm.cs, MainForm.*.cs (partials), UiResultsModel.cs, UiCheckImages.cs, UiShellIcons.cs}`.
Code-only WinForms (no designer files / .resx). Uses M8 classes (PreviewPanel, RecoverDialog, ImagingDialog, CarveTypesDialog,
HelpForm) exactly as listed in SPEC.md. Segoe UI 9pt, DPI-aware layouts (Dock/Anchor/TableLayoutPanel, AutoScaleMode.Dpi), no
fixed pixel layouts that break at 150%. Unicode glyphs instead of image resources. Nothing blocks the UI thread: all disk work runs
in `Task.Run`; the UI polls status/results with a `System.Windows.Forms.Timer` (200 ms).

## Program.cs
`[STAThread] Main`: ApplicationConfiguration.Initialize(); Application.SetUnhandledExceptionMode(CatchException); handlers for
Application.ThreadException and AppDomain.UnhandledException → write `%LOCALAPPDATA%\OpenSalvage\crash.log` and show a message
box (do not exit on ThreadException). Application.Run(new MainForm()).

## Layout
- MenuStrip: File (Open disk image…, Save session…, Load session…, Export file list to CSV…, Exit) · Scan (Quick scan, Deep scan,
  Pause/Resume, Stop, Carving file types…) · Tools (Create disk image…, Check recoverability of checked files, Refresh drives F5)
  · Help (Recovery tips, About).
- ToolStrip: "Source:" ToolStripComboBox (wide, ~420 px scaled) · ⟳ Refresh · 📂 Open image… | "Scan:" scope combo ("Entire device"
  + each partition) | ⚡ Quick Scan · 🔍 Deep Scan · ⏸ Pause/▶ Resume · ⏹ Stop | 💾 Recover Checked… | 🖴 Disk Image…
- Banner panel (top, hidden unless needed): yellow when not elevated ("Not running as administrator — physical drives cannot be read."
  + [Restart as administrator] button: ProcessStartInfo(Application.ExecutablePath){UseShellExecute = true, Verb = "runas"} then
  exit); info banner on SSD/system disk selection ("Never save recovered files to the drive you are recovering from…") with ✕ to dismiss.
- Body: SplitContainer (left 28%): TreeView (folders only) | right: SplitContainer horizontal-ish: top = filter bar + virtual
  ListView, bottom/right = PreviewPanel (Dock Fill). Remember splitter positions only in memory.
- StatusStrip: phase label (Spring), ProgressBar (Continuous; Marquee while Total == 0 during an operation), percent, speed, ETA,
  found counts ("123,456 files · 9,876 deleted · 321 carved"), checked summary ("Checked: 12 files, 4.5 GB"). Indicate PAUSED.
- Log: a collapsible bottom "Activity log" (TextBox, read-only, multiline) fed from OperationStatus.Log (drain each tick, cap 2000 lines).

## Sources
- At startup and on Refresh: load devices in the background (DeviceEnumerator.GetPhysicalDisks + GetVolumes) while the combo
  shows "Detecting drives…"; entries = physical disks (recommended, first), volumes, then "Open disk image file…". System disk
  entries are marked. Selecting "Open disk image file…" → OpenFileDialog (*.img;*.dd;*.raw;*.bin;*.iso;*.vhd;*.001|all files).
- Changing source: if the current session has items → confirm ("Discard current results?" / offer Save session first). Dispose the
  old DiskReader (only when no operation is running — otherwise refuse the change), open `DiskReader.Open(path)` (catch →
  message box with the exception message; UnauthorizedAccess → suggest restart as admin), create a new ScanSession
  {SourcePath, SourceDescription, SourceLength, SectorSize}, read partitions in the background (PartitionReader.Read) to fill the
  scope combo and put a line per partition in the log. Clear tree/list/preview.

## Operations (one at a time; recovery and quality check are also allowed while a scan is PAUSED)
- Each operation: new OperationControl + OperationStatus, `Task.Run`, buttons enabled/disabled by state, Pause toggles
  ctl.Pause/Resume, Stop → ctl.Cancel (confirm only for Stop during recovery). Completion → status text + log; exceptions → message
  box (OperationCanceledException → "Stopped"). Speed = moving average of ΔDone/Δt over the last ~5 s; ETA = (Total − Done)/speed.
- Quick scan: ScanEngine.QuickScan with ScanOptions defaults.
- Deep scan: options from scope (RangeStart/RangeEnd = selected partition or whole device) + carve types (CarveTypesDialog
  selection, null = all). If session.DeepScanNextOffset ≥ 0 for the same range → ask "Continue the interrupted deep scan from N% or
  start over?" (start over → set DeepScanNextOffset = −1). After a deep scan show the zero-filled percentage (session.ZeroBytes /
  DeepScannedBytes) and, when > 50%, a warning that the area is empty (TRIM/wipe) so less can be found.
- Recover checked: files = all session items with Checked && !IsDirectory (from the session snapshot). None → if rows are selected
  in the list, offer to recover those (folders expand to all descendant files); else message "Check the files/folders to recover".
  RecoverDialog → RecoveryEngine.Recover in the background → summary MessageBox (recovered/failed/skipped/zero-filled, report path)
  with "Open the destination folder?" (Process.Start explorer.exe "<folder>").
- Check recoverability: QualityChecker.CheckMany over checked files, then refresh the list.
- Disk image: `new ImagingDialog(session.SourcePath, session.SourceDescription).ShowDialog()`; if CreatedImagePath != null ask to
  open the image as the new source.
- Save/Load session (SessionStore, extension .ossession) in the background with a marquee; Load → if the session's SourcePath can be
  opened (device or image) use it, else ask the user to locate the image/device; then rebuild the tree/list from all items.
- Export CSV: CsvExporter.Export(session, files in current view or all, path).
- Closing while an operation runs → confirm, ctl.Cancel(), wait up to 5 s, then close. Dispose the reader on close.

## Results model (UiResultsModel.cs) — must scale to millions of items
- Each timer tick drain up to 50 000 new items (session.DrainNew) into: `Dictionary<long, List<RecoveredItem>> children` (keyed by
  ParentId; items may arrive before their parent), `Dictionary<long, RecoveredItem> byId`, roots list. Then incrementally update
  the tree: add nodes for new folders whose parent node exists and is populated (or for new roots); keep "lazy" placeholder
  children for unexpanded nodes. Refresh the visible list at most every 500 ms when its folder received new items.
- TreeView: folders only, lazy (populate on BeforeExpand), node text = folder name (+ " (deleted)" for deleted folders), deleted
  folders in dark red, virtual roots bold. Tri-state check images (UiCheckImages: unchecked/checked/mixed drawn with
  CheckBoxRenderer into a StateImageList, scaled to DPI); clicking the state image toggles: checking a folder checks every
  descendant file and folder (iterative walk), unchecking clears them; folder display state = computed from descendants
  (all/none/mixed; compute only for visible nodes, iterative, early exit on mixed; cache per refresh).
- ListView (Details, VirtualMode, FullRowSelect, double-buffered via reflection or subclass): columns Name, Size, Type (extension
  description), Modified, Created, Status ("Deleted"/"Existing"/"Carved"/"Lost (old MFT)"), Quality, Source, Path, Offset (hex).
  Rows = sub-folders then files of the selected tree folder; when any filter is active → all matching FILES recursively below the
  selected node (or everything if none selected), flat. Click header to sort (toggle asc/desc, stable, natural order by name).
  Row check boxes via StateImageList (toggle on click in the state-image area, Space toggles all selected rows), Ctrl+A selects all
  rows. Colors: deleted = dark red, carved = dark blue, Overwritten/Zeroed/NoData = gray. Small shell icons per extension via
  SHGetFileInfo(SHGFI_USEFILEATTRIBUTES|SHGFI_ICON|SHGFI_SMALLICON) cached in an ImageList (UiShellIcons); folders use the folder icon.
  Selection change → PreviewPanel.ShowItem(reader, item, session.GetPath(item)) (debounced 150 ms). Double-click folder → select it
  in the tree; Enter same.
- Filter bar (FlowLayoutPanel): search box (placeholder "Search names… (* ? wildcards)", Ctrl+F), category combo (All +
  FileTypes.CategoryName for each category), status combo (All, Deleted only, Existing only, Carved only, Lost (old MFT) only),
  min size / max size text boxes (Fmt.TryParseSize; invalid → red back color), modified from/to DateTimePickers with ShowCheckBox,
  quality combo (Any, Good only, Hide overwritten/zeroed/no data), [✕ Clear]. Debounce 300 ms; run the filtering on a
  background task for > 200 000 candidates (with a "Filtering…" label) and swap results in on completion (discard stale results).
  Label "Showing N items".
- Check commands (context menu + Edit-like menu items): Check all shown, Uncheck all shown, Invert shown, Uncheck everything,
  Check all files of this type (extension) everywhere. Maintain the checked summary incrementally (count + bytes of checked files).
- Context menu on list/tree: Recover…, Preview, Check, Uncheck, Check all ".ext" files, Copy name, Copy full path, Show in tree.
