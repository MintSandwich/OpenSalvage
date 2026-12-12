// M8 — disk imaging dialog: sector-by-sector copy of the (read-only) source into an image file.
using System.Diagnostics;
using OpenSalvage.Core;
using OpenSalvage.Core.Imaging;
using OpenSalvage.Core.IO;

namespace OpenSalvage;

public sealed class ImagingDialog : Form
{
    private readonly string _sourcePath;
    private readonly TextBox _dest = new();
    private readonly Button _browse = new(), _start = new(), _pause = new(), _cancel = new(), _close = new(), _open = new();
    private readonly CheckBox _resume = new();
    private readonly ProgressBar _progress = new();
    private readonly Label _progressText = new(), _stats = new(), _error = new(), _result = new();
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 250 };
    private readonly Stopwatch _clock = new();

    private OperationControl? _ctl;
    private OperationStatus? _status;
    private Task? _task;
    private bool _running, _closeWhenDone, _paused;
    private string _destPath = "";
    private long _firstDone = -1;
    private long _lastDone;
    private long _lastTicks;
    private double _speed;

    public string? CreatedImagePath { get; private set; }

    public ImagingDialog(string sourcePath, string sourceDescription)
    {
        _sourcePath = sourcePath ?? "";
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Segoe UI", 9f);
        Text = "Create disk image";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true; AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(12);

        var title = new Label { AutoSize = true, Font = new Font("Segoe UI Semibold", 11f), Text = "Create a disk image", Margin = new Padding(0, 0, 0, 6) };
        var purpose = new Label
        {
            AutoSize = true, MaximumSize = new Size(560, 0), Margin = new Padding(0, 0, 0, 8),
            Text = "Creates an exact sector-by-sector copy of the source. Recommended for failing drives: scan the image instead of the drive.",
        };
        var src = new Label { AutoSize = true, MaximumSize = new Size(560, 0), Margin = new Padding(0, 0, 0, 8), Text = "Source: " + sourceDescription };

        var destLabel = new Label { AutoSize = true, Text = "Save the image as (must be on a different drive):", Margin = new Padding(0, 0, 0, 3) };
        _dest.Dock = DockStyle.Fill;
        _dest.TextChanged += (_, _) => UpdateResumeBox();
        _browse.Text = "Browse…"; _browse.AutoSize = true;
        _browse.Click += (_, _) => Browse();
        var destRow = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Dock = DockStyle.Top, Margin = new Padding(0, 0, 0, 4) };
        destRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        destRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        destRow.Controls.Add(_dest, 0, 0);
        destRow.Controls.Add(_browse, 1, 0);

        _resume.Text = "Resume an interrupted image (file already exists)";
        _resume.AutoSize = true; _resume.Enabled = false; _resume.Margin = new Padding(0, 2, 0, 8);

        _progress.Dock = DockStyle.Top; _progress.Height = 20; _progress.Minimum = 0; _progress.Maximum = 1000;
        _progress.Margin = new Padding(0, 0, 0, 4);
        _progressText.AutoSize = true; _progressText.Text = "Not started"; _progressText.Margin = new Padding(0, 0, 0, 2);
        _stats.AutoSize = true; _stats.MaximumSize = new Size(560, 0); _stats.Margin = new Padding(0, 0, 0, 4);
        _error.AutoSize = true; _error.MaximumSize = new Size(560, 0); _error.ForeColor = Color.FromArgb(0xB0, 0, 0x20); _error.Margin = new Padding(0, 0, 0, 4);
        _result.AutoSize = true; _result.MaximumSize = new Size(560, 0); _result.ForeColor = Color.FromArgb(0x10, 0x6A, 0x20); _result.Margin = new Padding(0, 0, 0, 4);

        _start.Text = "Start"; _pause.Text = "Pause"; _cancel.Text = "Cancel"; _close.Text = "Close"; _open.Text = "Open this image for scanning";
        foreach (var b in new[] { _start, _pause, _cancel, _close, _open }) { b.AutoSize = true; b.MinimumSize = new Size(80, 28); }
        _pause.Enabled = false; _cancel.Enabled = false; _open.Visible = false;
        _start.Click += (_, _) => StartImaging();
        _pause.Click += (_, _) => TogglePause();
        _cancel.Click += (_, _) => { if (_running && Confirm("Stop creating the image? The partial image is kept and you can resume it later.")) _ctl?.Cancel(); };
        _close.Click += (_, _) => Close();
        _open.Click += (_, _) => { DialogResult = DialogResult.OK; Close(); };
        var buttons = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight, Dock = DockStyle.Top, Margin = new Padding(0, 6, 0, 0) };
        buttons.Controls.AddRange(new Control[] { _start, _pause, _cancel, _close, _open });

        var root = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, Dock = DockStyle.Fill, MinimumSize = new Size(580, 0) };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (Control c in new Control[] { title, purpose, src, destLabel, destRow, _resume, _progress, _progressText, _stats, _error, _result, buttons })
            root.Controls.Add(c);
        Controls.Add(root);
        CancelButton = _close;

        _timer.Tick += (_, _) => UpdateProgress();
        FormClosing += OnFormClosing;
        FormClosed += (_, _) => _timer.Dispose();
    }

    private static bool IsSameFile(string dest, string source)
    {
        try
        {
            if (source.Length == 0 || source.StartsWith(@"\\.\", StringComparison.Ordinal)) return false;
            return string.Equals(dest, Path.GetFullPath(source), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception) { return false; }
    }

    private static bool IsOpenable(string path)
    {
        try { return File.Exists(path); } catch { return false; }
    }

    private void UpdateResumeBox()
    {
        if (_running) return;
        string p = _dest.Text.Trim();
        bool exists = p.Length > 0 && IsOpenable(p);
        _resume.Enabled = exists;
        _resume.Checked = exists;
    }

    private void Browse()
    {
        using var dlg = new SaveFileDialog
        {
            Title = "Save disk image as",
            Filter = "Disk image (*.img)|*.img|All files (*.*)|*.*",
            DefaultExt = "img",
            AddExtension = true,
            OverwritePrompt = false,
            FileName = SuggestName(),
        };
        string cur = _dest.Text.Trim();
        try
        {
            if (cur.Length > 0)
            {
                string? dir = Path.GetDirectoryName(cur);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) dlg.InitialDirectory = dir;
                dlg.FileName = Path.GetFileName(cur);
            }
        }
        catch { }
        if (dlg.ShowDialog(this) == DialogResult.OK) _dest.Text = dlg.FileName;
    }

    private string SuggestName()
    {
        string n = _sourcePath;
        try
        {
            if (n.StartsWith(@"\\.\", StringComparison.Ordinal)) n = n[4..];
            else n = Path.GetFileNameWithoutExtension(n);
        }
        catch { }
        foreach (char c in Path.GetInvalidFileNameChars()) n = n.Replace(c, '_');
        if (n.Length == 0) n = "disk";
        return n.TrimEnd('_', ':') + ".img";
    }

    private bool Confirm(string text) =>
        MessageBox.Show(this, text, "Create disk image", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;

    private void SetRunning(bool running)
    {
        _running = running;
        _start.Enabled = !running;
        _pause.Enabled = running;
        _cancel.Enabled = running;
        _dest.Enabled = !running;
        _browse.Enabled = !running;
        if (running) _resume.Enabled = false; else UpdateResumeBox();
        _pause.Text = "Pause";
        _paused = false;
    }

    private void StartImaging()
    {
        _error.Text = ""; _result.Text = ""; _open.Visible = false;
        string dest = _dest.Text.Trim();
        if (dest.Length == 0) { _error.Text = "Choose where to save the image first."; return; }
        try
        {
            if (dest.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || !Path.IsPathRooted(dest)) { _error.Text = "Enter a full file path, for example D:\\disk.img."; return; }
            dest = Path.GetFullPath(dest);
            if (Directory.Exists(dest)) { _error.Text = "That path is a folder. Enter a file name."; return; }
            string? dir = Path.GetDirectoryName(dest);
            if (string.IsNullOrEmpty(dir)) { _error.Text = "Enter a full file path, for example D:\\disk.img."; return; }
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
        }
        catch (Exception ex) { _error.Text = "That location cannot be used: " + ex.Message; return; }
        if (IsSameFile(dest, _sourcePath))
        { _error.Text = "The image cannot be saved over its own source."; return; }

        bool exists = IsOpenable(dest);
        bool resume = exists && _resume.Checked;
        if (exists && !resume)
        {
            if (MessageBox.Show(this, "The file already exists and will be overwritten:\r\n" + dest + "\r\n\r\nContinue?", "Create disk image",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        }

        _destPath = dest;
        _ctl?.Dispose();
        var ctl = _ctl = new OperationControl();
        var status = _status = new OperationStatus();
        _firstDone = -1; _lastDone = 0; _lastTicks = 0; _speed = 0;
        _clock.Restart();
        SetRunning(true);
        _progress.Value = 0;
        _progressText.Text = "Opening the source…";
        _stats.Text = "";
        _timer.Start();

        string source = _sourcePath;
        bool doResume = resume;
        _task = Task.Run(() =>
        {
            string? failure = null;
            bool cancelled = false;
            try
            {
                using var reader = DiskReader.Open(source);
                status.SetPhase("Creating image", reader.Length);
                try
                {
                    if (DeviceGuard.IsSameDisk(dest, source))
                        throw new IOException("The image file is on the drive you are copying from. Choose a location on a different drive.");
                }
                catch (IOException) { throw; }
                catch (OperationCanceledException) { throw; }
                catch (Exception) { /* unknown disk mapping: do not block */ }

                long existing = 0;
                if (doResume) { try { existing = new FileInfo(dest).Length; } catch { existing = 0; } }
                long needed = Math.Max(0, reader.Length - Math.Min(existing, reader.Length));
                long free = -1;
                try
                {
                    string? root = Path.GetPathRoot(dest);
                    if (!string.IsNullOrEmpty(root)) free = new DriveInfo(root).AvailableFreeSpace;
                }
                catch (Exception) { free = -1; }
                if (free >= 0 && free < needed)
                    throw new IOException($"Not enough free space for the image: {Fmt.Size(needed)} needed, {Fmt.Size(free)} available. Choose another drive.");

                DiskImager.CreateImage(reader, dest, 0, reader.Length, doResume, ctl, status);
                if (reader.BadSectorCount > 0) status.BadSectors = Math.Max(status.BadSectors, reader.BadSectorCount);
            }
            catch (OperationCanceledException) { cancelled = true; }
            catch (DeviceLostException ex) { failure = "The drive was disconnected or stopped responding: " + ex.Message + "\r\nReconnect it and use Resume to continue."; }
            catch (Exception ex) { failure = ex.Message; }
            try
            {
                if (!IsDisposed && IsHandleCreated) BeginInvoke(new Action(() => Finished(failure, cancelled)));
                // else: dialog already gone; nothing to update (avoid touching controls off the UI thread)
            }
            catch (InvalidOperationException) { }
        });
    }

    private void TogglePause()
    {
        var ctl = _ctl;
        if (ctl == null || !_running) return;
        if (!_paused) { ctl.Pause(); _paused = true; _pause.Text = "Resume"; _clock.Stop(); _progressText.Text = "Paused"; }
        else { ctl.Resume(); _paused = false; _pause.Text = "Pause"; _clock.Start(); }
    }

    private void Finished(string? failure, bool cancelled)
    {
        _timer.Stop();
        if (_clock.IsRunning) _clock.Stop();
        UpdateProgress();
        SetRunning(false);
        bool complete = failure == null && !cancelled;
        if (failure != null) _error.Text = "Imaging stopped: " + failure;
        else if (cancelled) _result.Text = "Cancelled. The partial image was kept — tick Resume to continue later.";
        if (complete)
        {
            var st = _status;
            long bad = st?.BadSectors ?? 0;
            _progress.Value = _progress.Maximum;
            _progressText.Text = "Done";
            _result.Text = "The image was created: " + _destPath + (bad > 0 ? $"\r\n{bad:N0} unreadable sectors were filled with zeros." : "");
            CreatedImagePath = _destPath;
            _open.Visible = true;
        }
        _ctl?.Dispose();
        _ctl = null;
        _task = null;
        if (_closeWhenDone) { _closeWhenDone = false; Close(); }
    }

    private void UpdateProgress()
    {
        var st = _status;
        if (st == null) return;
        long done = Interlocked.Read(ref st.Done), total = Interlocked.Read(ref st.Total);
        long nowTicks = _clock.ElapsedTicks;
        if (_firstDone < 0) { _firstDone = done; _lastDone = done; _lastTicks = nowTicks; }
        double dt = (nowTicks - _lastTicks) / (double)Stopwatch.Frequency;
        if (dt >= 0.5 && !_paused)
        {
            double inst = (done - _lastDone) / dt;
            _speed = _speed <= 0 ? inst : _speed * 0.7 + inst * 0.3;
            _lastDone = done; _lastTicks = nowTicks;
        }
        if (total > 0) _progress.Value = (int)Math.Clamp(done * 1000.0 / total, 0, 1000);
        string pct = total > 0 ? $"{done * 100.0 / total:0.0}%  " : "";
        if (!_paused) _progressText.Text = $"{pct}{Fmt.Size(done)} of {(total > 0 ? Fmt.Size(total) : "?")}";
        string eta = "—";
        if (_speed > 1 && total > done) eta = Fmt.Duration(TimeSpan.FromSeconds((total - done) / _speed));
        long bad = Interlocked.Read(ref st.BadSectors);
        _stats.Text = $"Speed: {Fmt.Rate(_speed)}    Time left: {eta}    Elapsed: {Fmt.Duration(_clock.Elapsed)}    Bad sectors: {bad:N0}";
        while (st.Log.TryDequeue(out _)) { }
    }

    private void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        if (!_running) return;
        if (e.CloseReason != CloseReason.UserClosing) { _ctl?.Cancel(); }
        if (!Confirm("An image is still being created. Stop it and close? The partial image is kept and can be resumed later."))
        {
            e.Cancel = true;
            return;
        }
        // wait for the worker to finish cancelling, then close from Finished()
        _closeWhenDone = true;
        _ctl?.Cancel();
        e.Cancel = true;
        Enabled = false;
    }
}
