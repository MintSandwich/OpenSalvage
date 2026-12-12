// M9 — "Restore partition table" dialog: pick the lost partitions, GPT/MBR, backup file; shows exactly what will be written.
// The dialog only plans (reads the disk). Writing is done by MainForm.Restore.cs through PartitionTableRestorer.
using OpenSalvage.Core;
using OpenSalvage.Core.IO;
using OpenSalvage.Core.Partitions;

namespace OpenSalvage;

public sealed class RestoreTableDialog : Form
{
    private sealed class Row
    {
        public PartitionInfo Part = null!;
        public RestorePartType Type;
    }

    private static readonly (RestorePartType Type, string Text)[] TypeChoices =
    {
        (RestorePartType.BasicData, "Normal data partition (recommended)"),
        (RestorePartType.EfiSystem, "EFI system partition (boot partition of a UEFI computer)"),
        (RestorePartType.Recovery, "Windows recovery partition"),
    };

    private readonly IDiskReader _reader;
    private readonly ListView _list = new();
    private readonly ComboBox _typeBox = new();
    private readonly RadioButton _gpt = new(), _mbr = new();
    private readonly TextBox _backup = new(), _details = new();
    private readonly Button _browse = new(), _ok = new(), _cancel = new();
    private readonly Label _problem = new(), _summary = new(), _warnings = new(), _backupMsg = new();
    private readonly CheckBox _copied = new(), _force = new();
    private bool _loading = true;

    /// <summary>The plan the user confirmed (valid after DialogResult.OK).</summary>
    public RestorePlan? Plan { get; private set; }
    public string BackupPath { get; private set; } = "";
    public bool Force { get; private set; }

    private readonly string _sourceDescription;

    public RestoreTableDialog(IDiskReader reader, IReadOnlyList<PartitionInfo> candidates, string sourceDescription)
    {
        _reader = reader;
        _sourceDescription = sourceDescription;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Segoe UI", 9f);
        Text = "Restore partition table";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true; AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(12);

        var title = new Label { AutoSize = true, Font = new Font("Segoe UI Semibold", 11f), Text = "Restore the partition table (undo \"clean\")", Margin = new Padding(0, 0, 0, 6) };
        var intro = new Label
        {
            AutoSize = true, MaximumSize = new Size(640, 0), Margin = new Padding(0, 0, 0, 6),
            Text = "This disk has no partition table, but OpenSalvage found partitions that are still on it. This is what the Windows " +
                   "\"clean\" command leaves behind. Writing a new partition table that points at them usually makes Windows show the drive " +
                   "again with all its files.\r\n\r\nOnly a few sectors at the start and at the end of the disk are written. A backup of those " +
                   "sectors is saved first, and you can undo everything later from the Tools menu. Nothing inside your partitions is changed.\r\n\r\nIf Windows asks to format or repair the drive afterwards, always click Cancel.",
        };
        var disk = new Label { AutoSize = true, MaximumSize = new Size(640, 0), Margin = new Padding(0, 0, 0, 6), Text = "Disk: " + sourceDescription };

        var listLabel = new Label { AutoSize = true, Text = "Partitions to bring back (tick the ones you want):", Margin = new Padding(0, 0, 0, 3) };
        _list.Name = "PartitionList";
        _list.View = View.Details; _list.CheckBoxes = true; _list.FullRowSelect = true; _list.HideSelection = false; _list.MultiSelect = false;
        _list.Dock = DockStyle.Top; _list.Height = 110; _list.Margin = new Padding(0, 0, 0, 4);
        _list.Columns.Add("Partition", 160);
        _list.Columns.Add("File system", 90);
        _list.Columns.Add("Starts at", 90);
        _list.Columns.Add("Size", 90);
        _list.Columns.Add("Kind", 150);
        _list.ItemChecked += (_, _) => { if (!_loading) Rebuild(); };
        _list.SelectedIndexChanged += (_, _) => SyncTypeBox();

        var typeLabel = new Label { AutoSize = true, Text = "Kind of the selected partition:", Margin = new Padding(0, 4, 8, 0), Anchor = AnchorStyles.Left };
        _typeBox.Name = "PartitionKind";
        _typeBox.DropDownStyle = ComboBoxStyle.DropDownList; _typeBox.Width = 330; _typeBox.Enabled = false;
        foreach (var (_, text) in TypeChoices) _typeBox.Items.Add(text);
        _typeBox.SelectedIndexChanged += (_, _) => OnTypeChanged();
        var typeRow = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight, Dock = DockStyle.Top, Margin = new Padding(0, 0, 0, 6), WrapContents = false };
        typeRow.Controls.AddRange(new Control[] { typeLabel, _typeBox });

        _gpt.Name = "StyleGpt"; _gpt.Text = "GPT (recommended; used by all current PCs)"; _gpt.AutoSize = true;
        _mbr.Name = "StyleMbr"; _mbr.Text = "MBR (older style; at most 4 partitions, disks up to 2 TB)"; _mbr.AutoSize = true;
        _gpt.CheckedChanged += (_, _) => { if (!_loading && _gpt.Checked) Rebuild(); };
        _mbr.CheckedChanged += (_, _) => { if (!_loading && _mbr.Checked) Rebuild(); };
        var styleRow = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, Dock = DockStyle.Top, Margin = new Padding(0, 0, 0, 6), WrapContents = false };
        styleRow.Controls.Add(new Label { AutoSize = true, Text = "Partition table style:" });
        styleRow.Controls.AddRange(new Control[] { _gpt, _mbr });

        _problem.Name = "ProblemText";
        _problem.AutoSize = true; _problem.MaximumSize = new Size(640, 0); _problem.ForeColor = Color.FromArgb(0xB0, 0, 0x20); _problem.Margin = new Padding(0, 0, 0, 4);
        _summary.Name = "SummaryText";
        _summary.AutoSize = true; _summary.MaximumSize = new Size(640, 0); _summary.Margin = new Padding(0, 0, 0, 4);
        _warnings.Name = "WarningText";
        _warnings.AutoSize = true; _warnings.MaximumSize = new Size(640, 0); _warnings.ForeColor = Color.FromArgb(0x9A, 0x58, 0); _warnings.Margin = new Padding(0, 0, 0, 4);
        _details.Name = "PlanDetails";
        _details.Multiline = true; _details.ReadOnly = true; _details.ScrollBars = ScrollBars.Vertical; _details.WordWrap = true;
        _details.Font = new Font("Consolas", 8.5f); _details.Dock = DockStyle.Top; _details.Height = 90; _details.Margin = new Padding(0, 0, 0, 6);

        var backupLabel = new Label { AutoSize = true, Text = "Save a backup of the old sectors as (keep this file, on a different drive, to be able to undo):", Margin = new Padding(0, 0, 0, 3) };
        _backup.Name = "BackupPath"; _backup.Dock = DockStyle.Fill;
        _backup.Text = PartitionTableRestorer.SuggestBackupPath(reader.Path);
        _backup.TextChanged += (_, _) => UpdateBackupMessage();
        _browse.Text = "Browse…"; _browse.AutoSize = true;
        _browse.Click += (_, _) => Browse();
        var backupRow = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Dock = DockStyle.Top, Margin = new Padding(0, 0, 0, 2) };
        backupRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        backupRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        backupRow.Controls.Add(_backup, 0, 0);
        backupRow.Controls.Add(_browse, 1, 0);
        _backupMsg.Name = "BackupMessage";
        _backupMsg.AutoSize = true; _backupMsg.MaximumSize = new Size(640, 0); _backupMsg.ForeColor = Color.FromArgb(0xB0, 0, 0x20); _backupMsg.Margin = new Padding(0, 0, 0, 6);

        _copied.Name = "ConfirmCopied";
        _copied.AutoSize = true; _copied.MaximumSize = new Size(640, 0); _copied.Margin = new Padding(0, 2, 0, 4);
        _copied.Text = "I have copied my most important files elsewhere (recommended first: on an SSD, files that were deleted before the clean " +
                       "can be erased once Windows mounts the drive).";
        _copied.CheckedChanged += (_, _) => UpdateOk();
        _force.Name = "ConfirmForce";
        _force.AutoSize = true; _force.MaximumSize = new Size(640, 0); _force.Margin = new Padding(0, 2, 0, 4); _force.Visible = false;
        _force.CheckedChanged += (_, _) => UpdateOk();

        _ok.Name = "RestoreButton"; _ok.Text = "Restore"; _ok.Enabled = false;
        _cancel.Name = "CancelButton"; _cancel.Text = "Cancel";
        foreach (var b in new[] { _ok, _cancel }) { b.AutoSize = true; b.MinimumSize = new Size(90, 28); }
        _ok.Click += (_, _) => OnRestoreClicked();
        _cancel.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };
        var buttons = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Top, Margin = new Padding(0, 6, 0, 0) };
        buttons.Controls.AddRange(new Control[] { _cancel, _ok });

        var root = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, Dock = DockStyle.Fill, MinimumSize = new Size(660, 0) };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (Control c in new Control[] { title, intro, disk, listLabel, _list, typeRow, styleRow, _problem, _summary, _warnings, _details,
                     backupLabel, backupRow, _backupMsg, _copied, _force, buttons })
            root.Controls.Add(c);
        Controls.Add(root);
        CancelButton = _cancel;

        // fill the list
        var rows = new List<Row>();
        foreach (var p in candidates)
        {
            RestorePartType t;
            try { t = PartitionTableWriter.SuggestType(reader, p); }
            catch (IOException) { t = RestorePartType.BasicData; }   // includes a lost device: Rebuild will report it
            rows.Add(new Row { Part = p, Type = t });
        }
        int n = 0;
        foreach (var r in rows)
        {
            n++;
            var it = new ListViewItem(string.IsNullOrWhiteSpace(r.Part.Label) ? $"Partition {n}" : $"Partition {n} \"{r.Part.Label}\"") { Tag = r };
            it.SubItems.Add(FsNames.Of(r.Part.FileSystem));
            it.SubItems.Add(Fmt.Size(r.Part.Offset));
            it.SubItems.Add(Fmt.Size(r.Part.Length));
            it.SubItems.Add(KindText(r.Type));
            _list.Items.Add(it);
        }
        var selected = PartitionTableWriter.DefaultSelection(candidates.ToList());
        foreach (ListViewItem it in _list.Items)
            it.Checked = selected.Any(s => s.Offset == ((Row)it.Tag!).Part.Offset);

        var entries = selected.Select(RestoreEntry.From).ToList();
        bool gptFirst = true;
        try { gptFirst = PartitionTableWriter.SuggestStyle(reader.Length, reader.IsDevice ? reader.SectorSize : 512, entries) == TableStyle.Gpt; }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { }
        _gpt.Checked = gptFirst; _mbr.Checked = !gptFirst;
        _loading = false;
        Rebuild();
        UpdateBackupMessage();
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        int[] widths = { 170, 90, 90, 90, 150 };
        for (int i = 0; i < _list.Columns.Count && i < widths.Length; i++) _list.Columns[i].Width = LogicalToDeviceUnits(widths[i]);
    }

    private static string KindText(RestorePartType t) => t switch
    {
        RestorePartType.EfiSystem => "EFI system",
        RestorePartType.Recovery => "Recovery",
        _ => "Normal data",
    };

    private void SyncTypeBox()
    {
        if (_list.SelectedItems.Count == 0) { _typeBox.Enabled = false; return; }
        var r = (Row)_list.SelectedItems[0].Tag!;
        _loading = true;
        try
        {
            _typeBox.SelectedIndex = Array.FindIndex(TypeChoices, c => c.Type == r.Type);
            _typeBox.Enabled = true;
        }
        finally { _loading = false; }
    }

    private void OnTypeChanged()
    {
        if (_loading || _list.SelectedItems.Count == 0 || _typeBox.SelectedIndex < 0) return;
        var it = _list.SelectedItems[0];
        var r = (Row)it.Tag!;
        r.Type = TypeChoices[_typeBox.SelectedIndex].Type;
        it.SubItems[4].Text = KindText(r.Type);
        Rebuild();
    }

    private RestorePlan? _plan;

    private void Rebuild()
    {
        _plan = null;
        _force.Visible = false;
        _force.Checked = false;
        _summary.Text = ""; _warnings.Text = ""; _details.Text = ""; _problem.Text = "";
        var entries = new List<RestoreEntry>();
        foreach (ListViewItem it in _list.Items)
        {
            if (!it.Checked) continue;
            var r = (Row)it.Tag!;
            var e = RestoreEntry.From(r.Part);
            e.Type = r.Type;
            entries.Add(e);
        }
        if (entries.Count == 0)
        {
            _problem.Text = "Tick at least one partition.";
            UpdateOk();
            return;
        }
        var style = _mbr.Checked ? TableStyle.Mbr : TableStyle.Gpt;
        try
        {
            var plan = PartitionTableWriter.BuildPlan(_reader, style, entries);
            _plan = plan;
            int s = Math.Max(1, plan.SectorSize);
            long startSec = 0, endSec = 0;
            foreach (var w in plan.Writes)
            {
                long cnt = w.Data.Length / s;
                if (w.Offset < plan.DiskLength / 2) startSec += cnt; else endSec += cnt;
            }
            _summary.Text = endSec > 0
                ? $"This writes {startSec} sectors at the start and {endSec} at the end of the disk, about {Fmt.Size(plan.TotalBytes)} in all. Nothing inside your partitions is changed."
                : $"This writes {startSec} sector{(startSec == 1 ? "" : "s")} at the start of the disk, about {Fmt.Size(plan.TotalBytes)} in all. Nothing inside your partitions is changed.";
            if (plan.Warnings.Count > 0) _warnings.Text = "Warning: " + string.Join("\r\nWarning: ", plan.Warnings);
            _details.Text = plan.Describe().Replace("\r\n", "\n").Replace("\n", "\r\n");
            if (plan.RequiresForce)
            {
                _force.Text = $"The place where the table will be written is not empty ({plan.NonEmptyTargetSectors} sector(s) hold data that is not an empty " +
                              "partition table). I agree that it is replaced; the old sectors are saved in the backup first.";
                _force.Visible = true;
            }
        }
        catch (InvalidOperationException ex) { _problem.Text = ex.Message; }
        catch (IOException ex) { _problem.Text = "The disk could not be read: " + ex.Message; }
        UpdateOk();
    }

    private void UpdateBackupMessage()
    {
        string? err = PartitionTableRestorer.CheckBackupPath(_backup.Text.Trim(), _reader.Path);
        _backupMsg.Text = err ?? "";
        UpdateOk();
    }

    private void UpdateOk()
    {
        bool ok = _plan != null && _backupMsg.Text.Length == 0 && _backup.Text.Trim().Length > 0 && _copied.Checked
                  && (!_plan.RequiresForce || _force.Checked);
        if (_ok.Enabled != ok) _ok.Enabled = ok;
    }

    private void Browse()
    {
        using var dlg = new SaveFileDialog
        {
            Title = "Save the partition table backup as",
            Filter = "Partition table backup (*" + PartitionTableRestorer.BackupExtension + ")|*" + PartitionTableRestorer.BackupExtension,
            DefaultExt = PartitionTableRestorer.BackupExtension.TrimStart('.'),
            AddExtension = true,
            OverwritePrompt = false,
        };
        try
        {
            string cur = _backup.Text.Trim();
            string? dir = cur.Length > 0 ? Path.GetDirectoryName(cur) : null;
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) dlg.InitialDirectory = dir;
            dlg.FileName = cur.Length > 0 ? Path.GetFileName(cur) : "partition-table-backup" + PartitionTableRestorer.BackupExtension;
        }
        catch (ArgumentException) { }
        if (dlg.ShowDialog(this) == DialogResult.OK) _backup.Text = dlg.FileName;
    }

    private void OnRestoreClicked()
    {
        if (_plan == null || !_ok.Enabled) return;
        string backup = _backup.Text.Trim();
        var r = MessageBox.Show(this,
            $"Write the new partition table to:\r\n{_sourceDescription}\r\n({_plan.TargetPath}, {Fmt.Size(_plan.DiskLength)})\r\n\r\n" +
            $"{_plan.Entries.Count} partition(s) will be brought back. The old sectors are saved first in:\r\n{backup}\r\n\r\n" +
            "If Windows asks to format or repair the drive afterwards, always click Cancel. Keep the backup file on a different drive.\r\n\r\n" +
            "Continue?",
            "Restore partition table", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
        if (r != DialogResult.Yes) return;
        Plan = _plan;
        BackupPath = backup;
        Force = _plan.RequiresForce && _force.Checked;
        DialogResult = DialogResult.OK;
        Close();
    }
}
