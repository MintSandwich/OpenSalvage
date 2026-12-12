// M8 — "Recover files" dialog: destination folder, options, live validation.
using OpenSalvage.Core;
using OpenSalvage.Core.IO;

namespace OpenSalvage;

public sealed class RecoverDialog : Form
{
    private static string s_lastDestination = "";

    private readonly long _totalBytes;
    private readonly string _sourcePath;
    private readonly TextBox _folder = new();
    private readonly Button _browse = new();
    private readonly CheckBox _keepStructure = new(), _timestamps = new(), _skipZero = new(), _report = new();
    private readonly ComboBox _conflict = new();
    private readonly Label _status = new(), _space = new();
    private readonly Button _ok = new(), _cancel = new();
    private readonly System.Windows.Forms.Timer _debounce = new() { Interval = 350 };
    private int _validationId;
    private bool _valid;
    private bool _validating;

    public RecoveryOptions Options { get; private set; } = new();

    public RecoverDialog(int fileCount, long totalBytes, string sourcePath)
    {
        _totalBytes = Math.Max(0, totalBytes);
        _sourcePath = sourcePath ?? "";

        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Segoe UI", 9f);
        Text = "Recover files";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(12);

        var headline = new Label
        {
            AutoSize = true,
            Font = new Font("Segoe UI Semibold", 11f),
            Text = $"Recover {fileCount:N0} {(fileCount == 1 ? "file" : "files")} ({Fmt.Size(_totalBytes)})",
            Margin = new Padding(0, 0, 0, 8),
        };
        var note = new Label
        {
            AutoSize = true, MaximumSize = new Size(520, 0),
            Text = "The files are copied to the folder you choose. The drive you are recovering from is only read, never changed. " +
                   "Choose a folder on a different drive.",
            Margin = new Padding(0, 0, 0, 10),
        };

        var destLabel = new Label { AutoSize = true, Text = "Save recovered files to:", Margin = new Padding(0, 0, 0, 3) };
        _folder.Dock = DockStyle.Fill;
        _folder.Text = s_lastDestination;
        _folder.TextChanged += (_, _) => { SetPending(); _debounce.Stop(); _debounce.Start(); };
        _browse.Text = "Browse…";
        _browse.AutoSize = true;
        _browse.Click += (_, _) => Browse();
        var destRow = new TableLayoutPanel { ColumnCount = 2, RowCount = 1, Dock = DockStyle.Top, AutoSize = true, Margin = new Padding(0, 0, 0, 4) };
        destRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        destRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        destRow.Controls.Add(_folder, 0, 0);
        destRow.Controls.Add(_browse, 1, 0);

        _status.AutoSize = true; _status.MaximumSize = new Size(520, 0); _status.Margin = new Padding(0, 2, 0, 2);
        _space.AutoSize = true; _space.MaximumSize = new Size(520, 0); _space.Margin = new Padding(0, 0, 0, 8);

        Setup(_keepStructure, "Keep original folder structure", true);
        Setup(_timestamps, "Restore original timestamps", true);
        Setup(_skipZero, "Skip files that are completely empty (zero-filled)", false);
        Setup(_report, "Write a recovery report (CSV)", true);

        var conflictRow = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight, WrapContents = false, Margin = new Padding(0, 6, 0, 8) };
        conflictRow.Controls.Add(new Label { AutoSize = true, Text = "If a file already exists:", Margin = new Padding(0, 6, 8, 0) });
        _conflict.DropDownStyle = ComboBoxStyle.DropDownList;
        _conflict.Items.AddRange(new object[] { "Rename (keep both)", "Overwrite", "Skip" });
        _conflict.SelectedIndex = 0;
        _conflict.Width = 170;
        conflictRow.Controls.Add(_conflict);

        _ok.Text = "Recover"; _ok.AutoSize = true; _ok.MinimumSize = new Size(90, 28); _ok.Enabled = false;
        _ok.Click += (_, _) => OnOk();
        _cancel.Text = "Cancel"; _cancel.AutoSize = true; _cancel.MinimumSize = new Size(90, 28);
        _cancel.DialogResult = DialogResult.Cancel;
        var buttons = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Top, Margin = new Padding(0, 4, 0, 0) };
        buttons.Controls.Add(_cancel);
        buttons.Controls.Add(_ok);
        AcceptButton = _ok; CancelButton = _cancel;

        var root = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, Dock = DockStyle.Fill, MinimumSize = new Size(540, 0) };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (Control c in new Control[] { headline, note, destLabel, destRow, _status, _space, _keepStructure, _timestamps, _skipZero, _report, conflictRow, buttons })
        {
            root.Controls.Add(c);
        }
        Controls.Add(root);

        _debounce.Tick += (_, _) => { _debounce.Stop(); Validate(); };
        Shown += (_, _) => { _folder.Focus(); _folder.SelectionStart = _folder.Text.Length; Validate(); };
        FormClosed += (_, _) => { _debounce.Stop(); _debounce.Dispose(); Interlocked.Increment(ref _validationId); };
    }

    private static void Setup(CheckBox c, string text, bool on)
    {
        c.Text = text; c.Checked = on; c.AutoSize = true; c.Margin = new Padding(0, 2, 0, 2);
    }

    private void Browse()
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = "Choose a folder for the recovered files (on a different drive than the one you are recovering from)",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true,
        };
        string cur = _folder.Text.Trim();
        try { if (cur.Length > 0 && Directory.Exists(cur)) dlg.SelectedPath = cur; } catch { }
        if (dlg.ShowDialog(this) == DialogResult.OK) _folder.Text = dlg.SelectedPath;
    }

    private void SetPending()
    {
        _valid = false;
        _ok.Enabled = false;
        Interlocked.Increment(ref _validationId);
        _validating = true;
    }

    private enum Verdict { Empty, NotLocal, SameDisk, NoDrive, Ok }

    private sealed record ValidationResult(Verdict Verdict, long Free, string? Root, string? Error);

    private new void Validate()
    {
        string path = _folder.Text.Trim();
        int id = Interlocked.Increment(ref _validationId);
        _validating = true;
        _valid = false;
        _ok.Enabled = false;
        string src = _sourcePath;
        long need = _totalBytes;
        Task.Run(() => Evaluate(path, src)).ContinueWith(t =>
        {
            if (IsDisposed || !IsHandleCreated) return;
            try
            {
                BeginInvoke(new Action(() =>
                {
                    if (IsDisposed || id != _validationId) return;
                    _validating = false;
                    ApplyResult(t.IsCompletedSuccessfully ? t.Result : new ValidationResult(Verdict.NoDrive, 0, null, t.Exception?.GetBaseException().Message), need);
                }));
            }
            catch (InvalidOperationException) { }
        }, TaskScheduler.Default);
    }

    private static ValidationResult Evaluate(string path, string sourcePath)
    {
        if (path.Length == 0) return new ValidationResult(Verdict.Empty, 0, null, null);
        string full;
        try
        {
            if (path.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || !Path.IsPathRooted(path)) return new ValidationResult(Verdict.NotLocal, 0, null, null);
            full = Path.GetFullPath(path);
        }
        catch (Exception) { return new ValidationResult(Verdict.NotLocal, 0, null, null); }
        string? root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal) || root.Length < 3 || root[1] != ':')
            return new ValidationResult(Verdict.NotLocal, 0, null, null);

        long free = -1;
        try
        {
            var di = new DriveInfo(root);
            if (!di.IsReady || di.DriveType is DriveType.NoRootDirectory or DriveType.Unknown) return new ValidationResult(Verdict.NoDrive, 0, root, null);
            if (di.DriveType == DriveType.Network) return new ValidationResult(Verdict.NotLocal, 0, root, null);
            free = di.AvailableFreeSpace;
        }
        catch (Exception) { return new ValidationResult(Verdict.NoDrive, 0, root, null); }

        bool same = false;
        try { same = sourcePath.Length > 0 && DeviceGuard.IsSameDisk(full, sourcePath); }
        catch (OperationCanceledException) { throw; }
        catch (DeviceLostException) { throw; }
        catch (Exception) { same = false; }
        return new ValidationResult(same ? Verdict.SameDisk : Verdict.Ok, free, root, null);
    }

    private void ApplyResult(ValidationResult r, long need)
    {
        _valid = false;
        _space.Text = "";
        var red = Color.FromArgb(0xB0, 0x00, 0x20);
        var amber = Color.FromArgb(0x9A, 0x5B, 0x00);
        switch (r.Verdict)
        {
            case Verdict.Empty:
                _status.ForeColor = SystemColors.GrayText; _status.Text = "Choose a destination folder."; break;
            case Verdict.NotLocal:
                _status.ForeColor = red; _status.Text = "Enter a full folder path on a local drive, for example D:\\Recovered."; break;
            case Verdict.NoDrive:
                _status.ForeColor = red; _status.Text = "That drive is not available or not ready." + (r.Error != null ? " (" + r.Error + ")" : ""); break;
            case Verdict.SameDisk:
                _status.ForeColor = red;
                _status.Text = "This folder is on the drive you are recovering from. Saving there can overwrite the very files you want back. Choose a folder on a different drive (e.g. an external disk).";
                break;
            default:
                _valid = true;
                _status.ForeColor = SystemColors.ControlText; _status.Text = "";
                _space.ForeColor = SystemColors.ControlText;
                _space.Text = $"Free space on {r.Root}: {Fmt.Size(r.Free)}";
                if (need > r.Free)
                {
                    _space.ForeColor = amber;
                    _space.Text += $" — less than the {Fmt.Size(need)} needed. Recovery may stop when the drive is full.";
                }
                break;
        }
        _ok.Enabled = _valid;
    }

    private void OnOk()
    {
        if (!_valid || _validating) { Validate(); return; }
        string path = _folder.Text.Trim();
        string full;
        try
        {
            full = Path.GetFullPath(path);
            // final synchronous guard: never save onto the source disk
            if (_sourcePath.Length > 0 && DeviceGuard.IsSameDisk(full, _sourcePath))
            {
                ApplyResult(new ValidationResult(Verdict.SameDisk, 0, null, null), _totalBytes);
                return;
            }
            Directory.CreateDirectory(full);
        }
        catch (OperationCanceledException) { throw; }
        catch (DeviceLostException) { throw; }
        catch (Exception ex)
        {
            MessageBox.Show(this, "The destination folder could not be created:\r\n" + ex.Message, "Recover files", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        s_lastDestination = full;
        Options = new RecoveryOptions
        {
            DestinationFolder = full,
            KeepFolderStructure = _keepStructure.Checked,
            RestoreTimestamps = _timestamps.Checked,
            SkipZeroFilled = _skipZero.Checked,
            WriteReport = _report.Checked,
            OnConflict = _conflict.SelectedIndex switch { 1 => ConflictMode.Overwrite, 2 => ConflictMode.Skip, _ => ConflictMode.Rename },
        };
        DialogResult = DialogResult.OK;
        Close();
    }
}
