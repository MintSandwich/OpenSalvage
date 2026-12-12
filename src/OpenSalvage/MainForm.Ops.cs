using System.Diagnostics;
using OpenSalvage.Core;
using OpenSalvage.Core.Imaging;
using OpenSalvage.Core.IO;
using OpenSalvage.Core.Recovery;
using OpenSalvage.Core.Scanning;

namespace OpenSalvage;

public sealed partial class MainForm
{
    private sealed class UiOperation
    {
        public string Name = "";
        public bool Secondary, CanControl = true, IsRecovery;
        public readonly OperationControl Ctl = new();
        public readonly OperationStatus Status = new();
        public Task? Task;
        public double Speed;
        private readonly Queue<(long T, long D)> _samples = new();
        private string _phase = "";

        public void Sample()
        {
            long now = Environment.TickCount64;
            string ph = Status.Phase;
            if (ph != _phase) { _phase = ph; _samples.Clear(); Speed = 0; }
            long done = Interlocked.Read(ref Status.Done);
            _samples.Enqueue((now, done));
            while (_samples.Count > 1 && now - _samples.Peek().T > 5000) _samples.Dequeue();
            var first = _samples.Peek();
            double dt = (now - first.T) / 1000.0;
            if (dt >= 0.4 && done >= first.D) Speed = (done - first.D) / dt;
        }
    }

    private UiOperation? _primary, _secondary;
    private string _idleText = "Ready";
    private bool _needAdopt;

    private bool AnyOperationRunning => _primary != null || _secondary != null;
    private UiOperation? ActiveOp => _secondary ?? _primary;
    private bool CanRunSecondaryNow => _secondary == null && (_primary == null || _primary.Ctl.IsPaused);

    private void SetIdleText(string t) => _idleText = t;

    private void Info(string text) =>
        MessageBox.Show(this, text, "OpenSalvage", MessageBoxButtons.OK, MessageBoxIcon.Information);

    // ------------------------------------------------------------------ operation runner

    private async Task<bool> RunOperationAsync(string name, bool secondary, Action<OperationControl, OperationStatus> work,
                                               bool canControl = true, bool isRecovery = false)
    {
        var op = new UiOperation { Name = name, Secondary = secondary, CanControl = canControl, IsRecovery = isRecovery };
        if (secondary) _secondary = op; else _primary = op;
        op.Status.SetPhase(name, 0);
        Log(name + " started.");
        UpdateUiState();
        bool ok = false;
        try
        {
            op.Task = Task.Run(() => work(op.Ctl, op.Status));
            await op.Task;
            ok = true;
            Log(name + " finished.");
        }
        catch (OperationCanceledException)
        {
            Log(name + ": stopped.");
            _idleText = name + ": stopped";
        }
        catch (DeviceLostException ex)
        {
            _idleText = name + ": device lost";
            ReportDeviceLost(ex);
        }
        catch (Exception ex)
        {
            Log($"{name} failed: {ex.Message}");
            _idleText = name + ": failed";
            if (!_closing) MessageBox.Show(this, $"{name} failed:\r\n{ex.Message}", "OpenSalvage", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            FlushOpLog(op);
            if (secondary) _secondary = null; else _primary = null;
            op.Ctl.Dispose();
            _needAdopt = true;
            if (!_closing) UpdateUiState();
        }
        return ok;
    }

    private void FlushOpLog(UiOperation op)
    {
        var sb = new System.Text.StringBuilder();
        int n = 0;
        while (n++ < 5000 && op.Status.Log.TryDequeue(out var line)) { sb.Append(line).Append("\r\n"); _logLines++; }
        if (sb.Length > 0) AppendLog(sb.ToString(), false);
    }

    // ------------------------------------------------------------------ state of buttons

    private static void En(bool v, params ToolStripItem[] items)
    {
        foreach (var i in items) if (i.Enabled != v) i.Enabled = v;
    }

    private void UpdateUiState()
    {
        bool idle = !AnyOperationRunning;
        bool hasSrc = _reader != null;
        bool canSecond = CanRunSecondaryNow;
        bool hasItems = _session.ItemCount > 0;
        var active = ActiveOp;

        En(idle && hasSrc, _btnQuick, _btnDeep, _miQuick, _miDeep);
        En(idle && hasSrc, _btnImage, _miImage);
        UpdateRestoreUiState(idle);
        En(hasSrc && hasItems && canSecond, _btnRecover, _miRecover, _miQuality);
        En((hasSrc || hasItems) && canSecond, _miSave, _miExport);
        En(idle, _miLoad, _miOpenImg, _btnOpenImg, _btnRefresh, _miRefresh);
        En(active != null && active.CanControl, _btnPause, _btnStop, _miPause, _miStop);
        bool paused = active != null && active.Ctl.IsPaused;
        string pt = paused ? "▶ Resume" : "⏸ Pause";
        if (_btnPause.Text != pt) { _btnPause.Text = pt; _miPause.Text = paused ? "Resume" : "Pause"; }
        bool combos = idle && !_devicesLoading;
        if (_srcCombo.Enabled != combos) _srcCombo.Enabled = combos;
        if (_scopeCombo.Enabled != idle) _scopeCombo.Enabled = idle;
    }

    private void UpdateStatusStrip()
    {
        var s = _session;
        var op = ActiveOp;
        if (op != null)
        {
            op.Sample();
            var st = op.Status;
            long done = Interlocked.Read(ref st.Done), total = Interlocked.Read(ref st.Total);
            string phase = string.IsNullOrEmpty(st.Phase) ? op.Name : st.Phase;
            string detail = st.Detail;
            bool paused = op.Ctl.IsPaused;
            string text = phase + (detail.Length > 0 ? " — " + detail : "");
            if (paused) text += "   ⏸ PAUSED";
            else if (op.Secondary && _primary != null && _primary.Ctl.IsPaused) text += "   (scan paused)";
            _stPhase.Text = text;
            if (total <= 0)
            {
                SetBarStyle(ProgressBarStyle.Marquee);
                _stPercent.Text = "";
                _stEta.Text = "";
            }
            else
            {
                SetBarStyle(ProgressBarStyle.Continuous);
                double frac = Math.Clamp((double)done / total, 0, 1);
                _stProgress.Value = (int)(frac * 1000);
                _stPercent.Text = $"{frac * 100:0.0}%";
                double rem = op.Speed > 0 ? (total - done) / op.Speed : -1;
                _stEta.Text = !paused && rem >= 0 && rem < 8_000_000 ? "ETA " + Fmt.Duration(TimeSpan.FromSeconds(rem)) : "";
            }
            _stSpeed.Text = paused ? "" : st.Unit == "bytes" ? Fmt.Rate(op.Speed) : op.Speed > 0 ? $"{op.Speed:N0} {st.Unit}/s" : "";
        }
        else
        {
            _stPhase.Text = _idleText;
            SetBarStyle(ProgressBarStyle.Continuous);
            if (_stProgress.Value != 0) _stProgress.Value = 0;
            _stPercent.Text = ""; _stSpeed.Text = ""; _stEta.Text = "";
        }
        _stFound.Text = $"{s.FileCount:N0} files · {s.DeletedCount:N0} deleted · {s.CarvedCount:N0} carved";
        _stChecked.Text = $"Checked: {_model.CheckedCount:N0} files, {Fmt.Size(_model.CheckedBytes)}";
    }

    private void SetBarStyle(ProgressBarStyle style)
    {
        if (_lastBarStyle == style) return;
        _lastBarStyle = style;
        _stProgress.Style = style;
    }

    // ------------------------------------------------------------------ pause / stop

    private void TogglePause()
    {
        var op = ActiveOp;
        if (op == null || !op.CanControl) return;
        if (op.Ctl.IsPaused) op.Ctl.Resume(); else op.Ctl.Pause();
        UpdateUiState();
    }

    private void StopActive()
    {
        var op = ActiveOp;
        if (op == null || !op.CanControl) return;
        if (op.IsRecovery &&
            MessageBox.Show(this, "Stop the recovery? Files already copied are kept.", "Stop recovery", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            return;
        op.Ctl.Cancel();
    }

    // ------------------------------------------------------------------ scans

    private bool CanStartScan()
    {
        if (_reader == null) { Info("Choose a drive or disk image as the source first."); return false; }
        if (AnyOperationRunning) { Info("Another operation is already running."); return false; }
        return true;
    }

    private async Task QuickScanAsync()
    {
        if (!CanStartScan()) return;
        var session = _session;
        var engine = new ScanEngine(_reader!, session);
        bool ok = await RunOperationAsync("Quick scan", false, (ctl, st) => engine.QuickScan(new ScanOptions(), ctl, st));
        AfterScan(session, ok, "Quick scan");
    }

    private async Task DeepScanAsync()
    {
        if (!CanStartScan()) return;
        var reader = _reader!;
        var session = _session;
        var scope = _scopeCombo.SelectedItem as ScopeEntry ?? new ScopeEntry { Start = 0, End = -1 };
        long start = scope.Start;
        long end = scope.End < 0 ? reader.Length : Math.Min(scope.End, reader.Length);
        if (end <= start) { Info("The selected scan range is empty."); return; }
        if (session.DeepScanNextOffset >= start && session.DeepScanNextOffset < end &&
            session.DeepScanRangeStart == start && session.DeepScanRangeEnd == end)
        {
            double pct = (session.DeepScanNextOffset - start) * 100.0 / (end - start);
            var r = MessageBox.Show(this,
                $"A previous deep scan of this area was interrupted at {pct:0.#}%.\r\n\r\nYes = continue from there\r\nNo = start over\r\nCancel = do nothing",
                "Continue deep scan?", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
            if (r == DialogResult.Cancel) return;
            if (r == DialogResult.No) session.DeepScanNextOffset = -1;
        }
        var options = new ScanOptions { RangeStart = start, RangeEnd = scope.End < 0 ? -1 : end, CarveExtensions = _carveTypes };
        var engine = new ScanEngine(reader, session);
        bool ok = await RunOperationAsync("Deep scan", false, (ctl, st) => engine.DeepScan(options, ctl, st));
        AfterScan(session, ok, "Deep scan");
        if (ok && ReferenceEquals(session, _session) && session.DeepScannedBytes > 0)
        {
            double zeroPct = session.ZeroBytes * 100.0 / session.DeepScannedBytes;
            Log($"Deep scan: {zeroPct:0.#}% of the scanned area is all zeros.");
            if (zeroPct > 50)
                MessageBox.Show(this,
                    $"{zeroPct:0}% of the scanned area is completely empty (all zeros).\r\n\r\n" +
                    "On SSDs this usually means the deleted data was erased by TRIM, or the drive was wiped, so fewer files can be found and some may be empty.",
                    "Mostly empty area", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void AfterScan(ScanSession session, bool ok, string name)
    {
        if (_closing || !ReferenceEquals(session, _session)) return;
        RebuildScope();
        if (ok) _idleText = $"{name} complete — {session.FileCount:N0} files found ({session.DeletedCount:N0} deleted, {session.CarvedCount:N0} carved)";
    }

    private void ChooseCarveTypes()
    {
        using var dlg = new CarveTypesDialog(_carveTypes);
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        _carveTypes = dlg.Selected;
        Log(_carveTypes == null ? "Carving: all file types." : $"Carving: {_carveTypes.Count} file type(s) selected.");
    }

    // ------------------------------------------------------------------ recovery

    private Task RecoverCheckedAsync() => RecoverAsync(null);

    private async Task RecoverAsync(IReadOnlyList<RecoveredItem>? explicitItems)
    {
        if (_reader == null) { Info("The source is not available, so files cannot be recovered. Open the source first."); return; }
        if (!CanRunSecondaryNow) { Info("Pause or stop the running operation first."); return; }
        List<RecoveredItem> files;
        if (explicitItems != null) files = _model.CollectFiles(explicitItems);
        else
        {
            files = new List<RecoveredItem>();
            foreach (var it in _session.Snapshot()) if (it.Checked && !it.IsDirectory) files.Add(it);
            if (files.Count == 0)
            {
                var sel = SelectedRows();
                var selFiles = sel.Count > 0 ? _model.CollectFiles(sel) : new List<RecoveredItem>();
                if (selFiles.Count == 0) { Info("Check the files/folders to recover (tick the boxes), then try again."); return; }
                if (MessageBox.Show(this, $"Nothing is checked. Recover the {selFiles.Count:N0} selected file(s) instead?", "Recover",
                        MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                files = selFiles;
            }
        }
        if (files.Count == 0) { Info("There are no files to recover in this selection."); return; }
        long total = 0;
        foreach (var f in files) total += Math.Max(0, f.Size);

        RecoveryOptions options;
        using (var dlg = new RecoverDialog(files.Count, total, _session.SourcePath))
        {
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            options = dlg.Options;
        }
        var reader = _reader;
        var session = _session;
        if (reader == null || !ReferenceEquals(session, _session) || !CanRunSecondaryNow) return;
        var engine = new RecoveryEngine(reader, session);
        RecoveryResult? result = null;
        bool ok = await RunOperationAsync("Recovering files", true, (ctl, st) => result = engine.Recover(files, options, ctl, st), true, true);
        if (_closing) return;
        if (result == null)
        {
            if (!ok) Info("Recovery was stopped or failed. Files copied before that are kept in the destination folder.");
            return;
        }
        var r = result;
        var sb = new System.Text.StringBuilder();
        sb.AppendLine(r.Cancelled ? "Recovery stopped." : "Recovery finished.");
        sb.AppendLine();
        sb.AppendLine($"Recovered: {r.Recovered:N0} files ({Fmt.Size(r.BytesWritten)})");
        sb.AppendLine($"Failed: {r.Failed:N0}");
        sb.AppendLine($"Skipped: {r.Skipped:N0}");
        sb.AppendLine($"Zero-filled: {r.ZeroFilled:N0}");
        if (!string.IsNullOrEmpty(r.ReportPath)) sb.AppendLine($"Report: {r.ReportPath}");
        if (r.Errors.Count > 0) sb.AppendLine($"\r\nFirst problem: {r.Errors[0]}");
        sb.AppendLine().Append("Open the destination folder?");
        Log($"Recovery result: {r.Recovered} recovered, {r.Failed} failed, {r.Skipped} skipped, {r.ZeroFilled} zero-filled.");
        _idleText = $"Recovered {r.Recovered:N0} files to {options.DestinationFolder}";
        if (MessageBox.Show(this, sb.ToString(), "Recovery summary", MessageBoxButtons.YesNo,
                r.Failed > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information) == DialogResult.Yes)
        {
            try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{options.DestinationFolder}\"") { UseShellExecute = true }); }
            catch (Exception ex) when (ex is not OperationCanceledException) { Log("Could not open the folder: " + ex.Message); }
        }
    }

    private async Task CheckQualityAsync()
    {
        if (_reader == null) { Info("The source is not available."); return; }
        if (!CanRunSecondaryNow) { Info("Pause or stop the running operation first."); return; }
        var files = new List<RecoveredItem>();
        foreach (var it in _session.Snapshot()) if (it.Checked && !it.IsDirectory) files.Add(it);
        if (files.Count == 0) { Info("Check some files first, then check their recoverability."); return; }
        var reader = _reader;
        bool ok = await RunOperationAsync("Checking recoverability", true, (ctl, st) => QualityChecker.CheckMany(reader, files, ctl, st));
        if (_closing) return;
        if (ok) _idleText = $"Checked recoverability of {files.Count:N0} files";
        _list.Invalidate();
        _rowsDirty = true;
    }

    // ------------------------------------------------------------------ imaging

    private void CreateDiskImage()
    {
        if (_reader == null) { Info("Choose a source first."); return; }
        if (AnyOperationRunning) { Info("Another operation is running."); return; }
        string? created;
        using (var dlg = new ImagingDialog(_session.SourcePath, _session.SourceDescription))
        {
            dlg.ShowDialog(this);
            created = dlg.CreatedImagePath;
        }
        if (created == null) return;
        if (MessageBox.Show(this, "The disk image was created:\r\n" + created + "\r\n\r\nOpen this image as the new source for scanning?",
                "Disk image", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
            _ = OpenImageFileAsync(created);
    }

    // ------------------------------------------------------------------ session files

    private async Task<bool> SaveSessionAsync()
    {
        if (_session.ItemCount == 0 && _reader == null) { Info("There is nothing to save yet."); return false; }
        if (!CanRunSecondaryNow) { Info("Pause or stop the running operation first."); return false; }
        string suggested = "session";
        try { suggested = System.IO.Path.GetFileNameWithoutExtension(_session.SourcePath.TrimEnd('\\', ':', '.')); } catch (ArgumentException) { }
        if (string.IsNullOrWhiteSpace(suggested)) suggested = "session";
        using var dlg = new SaveFileDialog
        {
            Title = "Save scan session",
            Filter = "OpenSalvage session (*" + SessionStore.FileExtension + ")|*" + SessionStore.FileExtension,
            DefaultExt = SessionStore.FileExtension.TrimStart('.'),
            AddExtension = true,
            FileName = suggested + SessionStore.FileExtension,
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return false;
        var session = _session;
        string path = dlg.FileName;
        bool ok = await RunOperationAsync("Saving session", true, (ctl, st) => SessionStore.Save(session, path, st), false);
        if (ok) { Log("Session saved to " + path); _idleText = "Session saved: " + path; }
        return ok;
    }

    private async Task LoadSessionAsync()
    {
        if (AnyOperationRunning) { Info("Stop the current operation first."); return; }
        using var dlg = new OpenFileDialog
        {
            Title = "Load scan session",
            Filter = "OpenSalvage session (*" + SessionStore.FileExtension + ")|*" + SessionStore.FileExtension + "|All files (*.*)|*.*",
            CheckFileExists = true,
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        if (!await ConfirmDiscardAsync()) return;
        if (AnyOperationRunning) return;
        string path = dlg.FileName;
        ScanSession? loaded = null;
        bool ok = await RunOperationAsync("Loading session", false, (ctl, st) => loaded = SessionStore.Load(path, st), false);
        if (!ok || loaded == null || _closing) return;

        string srcPath = loaded.SourcePath;
        DiskReader? reader = null;
        while (true)
        {
            try
            {
                string p = srcPath;
                reader = await Task.Run(() => DiskReader.Open(p));
                break;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var r = MessageBox.Show(this,
                    $"The original source of this session could not be opened:\r\n{srcPath}\r\n({ex.Message})\r\n\r\n" +
                    "Yes = locate the disk image now\r\nNo = browse the results without the source (preview and recovery disabled)\r\nCancel = abort loading",
                    "Source not available", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
                if (r == DialogResult.Cancel) return;
                if (r == DialogResult.No) break;
                using var ofd = new OpenFileDialog { Title = "Locate the disk image or source", Filter = ImageFilter, CheckFileExists = true };
                if (ofd.ShowDialog(this) == DialogResult.OK) srcPath = ofd.FileName;
            }
        }
        if (_closing) { reader?.Dispose(); return; }
        if (reader != null)
        {
            if (!string.Equals(srcPath, loaded.SourcePath, StringComparison.OrdinalIgnoreCase)) loaded.SourcePath = srcPath;
            if (loaded.SourceLength > 0 && reader.Length != loaded.SourceLength)
                Log($"Warning: the opened source is {Fmt.Size(reader.Length)} but the session was made from {Fmt.Size(loaded.SourceLength)}.");
            loaded.SourceLength = reader.Length;
            loaded.SectorSize = reader.SectorSize;
        }
        var kind = srcPath.Contains("PhysicalDrive", StringComparison.OrdinalIgnoreCase) ? DeviceKind.PhysicalDisk
                 : srcPath.StartsWith(@"\\.\", StringComparison.Ordinal) ? DeviceKind.Volume : DeviceKind.ImageFile;
        var info = new DeviceInfo
        {
            Path = srcPath,
            DisplayName = string.IsNullOrWhiteSpace(loaded.SourceDescription) ? srcPath : loaded.SourceDescription,
            Kind = kind,
            Size = loaded.SourceLength,
            SectorSize = loaded.SectorSize,
        };
        InstallSource(reader, info, loaded);
        Log($"Session loaded: {loaded.ItemCount:N0} items from {path}");
        _idleText = $"Session loaded — {loaded.FileCount:N0} files";
    }

    // ------------------------------------------------------------------ CSV export

    private async Task ExportCsvAsync()
    {
        if (_model.All.Count == 0 && _session.ItemCount == 0) { Info("There are no results to export yet."); return; }
        if (!CanRunSecondaryNow) { Info("Pause or stop the running operation first."); return; }
        List<RecoveredItem> files;
        bool scoped = _filter.Active || _curNode != null;
        bool useView = false;
        if (scoped)
        {
            var r = MessageBox.Show(this, "Export only the files in the current view?\r\n\r\nYes = current view    No = all files    Cancel = abort",
                "Export file list", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
            if (r == DialogResult.Cancel) return;
            useView = r == DialogResult.Yes;
        }
        if (useView) files = _model.CollectFiles(_rows);
        else
        {
            files = new List<RecoveredItem>(_model.All.Count);
            foreach (var it in _model.All) if (!it.IsDirectory) files.Add(it);
        }
        using var dlg = new SaveFileDialog { Title = "Export file list", Filter = "CSV file (*.csv)|*.csv", DefaultExt = "csv", AddExtension = true, FileName = "opensalvage-files.csv" };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        var session = _session;
        string path = dlg.FileName;
        bool ok = await RunOperationAsync("Exporting file list", true, (ctl, st) => CsvExporter.Export(session, files, path), false);
        if (ok) { Log($"Exported {files.Count:N0} files to {path}"); _idleText = "File list exported: " + path; }
    }
}
