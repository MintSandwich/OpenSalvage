using OpenSalvage.Core;
using OpenSalvage.Core.IO;

namespace OpenSalvage;

/// <summary>Main window: layout, wiring, timer, closing. Logic lives in the MainForm.*.cs partials.</summary>
public sealed partial class MainForm : Form
{
    // ---- state ----
    private ScanSession _session = new();
    private DiskReader? _reader;
    private UiResultsModel _model = new();
    private HashSet<string>? _carveTypes;           // null = all types
    private bool _closing, _closeApproved;

    // ---- chrome ----
    private MenuStrip _menu = null!;
    private ToolStrip _tool = null!;
    private ToolStripComboBox _srcCombo = null!, _scopeCombo = null!;
    private ToolStripButton _btnRefresh = null!, _btnOpenImg = null!, _btnQuick = null!, _btnDeep = null!,
        _btnPause = null!, _btnStop = null!, _btnRecover = null!, _btnImage = null!;
    private ToolStripMenuItem _miOpenImg = null!, _miSave = null!, _miLoad = null!, _miExport = null!, _miQuick = null!,
        _miDeep = null!, _miPause = null!, _miStop = null!, _miCarve = null!, _miImage = null!, _miQuality = null!,
        _miRefresh = null!, _miRecover = null!;
    private Panel _banner = null!;
    private Label _bannerText = null!;
    private Button _bannerBtn = null!, _bannerClose = null!;
    private SplitContainer _split = null!, _split2 = null!;
    private UiTreeView _tree = null!;
    private UiListView _list = null!;
    private PreviewPanel _preview = null!;
    private StatusStrip _status = null!;
    private ToolStripStatusLabel _stPhase = null!, _stPercent = null!, _stSpeed = null!, _stEta = null!, _stFound = null!, _stChecked = null!;
    private ToolStripProgressBar _stProgress = null!;
    private Panel _logPanel = null!;
    private Button _logToggle = null!;
    private TextBox _logBox = null!;
    private bool _logOpen;
    private UiShellIcons _icons = null!;
    private ImageList _checkImages = null!;
    private System.Windows.Forms.Timer _timer = null!, _previewTimer = null!, _filterTimer = null!;
    private ProgressBarStyle _lastBarStyle = ProgressBarStyle.Continuous;

    private readonly string? _startupSource;

    public MainForm() : this(null) { }

    public MainForm(string? startupSource)
    {
        _startupSource = string.IsNullOrWhiteSpace(startupSource) ? null : startupSource;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96F, 96F);
        Font = new Font("Segoe UI", 9F);
        Text = "OpenSalvage — free data recovery";
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(1280, 780);
        MinimumSize = new Size(900, 560);
        KeyPreview = true;

        _icons = new UiShellIcons(this);
        _checkImages = UiCheckImages.Create(this);
        BuildUi();

        _timer = new System.Windows.Forms.Timer { Interval = 200 };
        _timer.Tick += OnTick;
        _previewTimer = new System.Windows.Forms.Timer { Interval = 150 };
        _previewTimer.Tick += OnPreviewTimer;
        _filterTimer = new System.Windows.Forms.Timer { Interval = 300 };
        _filterTimer.Tick += OnFilterTimer;
        _timer.Start();

        UpdateUiState();
        UpdateBanner();
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        ApplyDpiSizes();
        SetupSplitters();
        _ = RefreshDevicesAsync();
        if (_startupSource != null) _ = OpenStartupSourceAsync(_startupSource);
    }

    // ------------------------------------------------------------------ layout

    private ToolStripMenuItem Mi(string text, EventHandler click, Keys keys = Keys.None)
    {
        var mi = new ToolStripMenuItem(text);
        if (keys != Keys.None) mi.ShortcutKeys = keys;
        mi.Click += click;
        return mi;
    }

    private void BuildUi()
    {
        SuspendLayout();

        // ---- menu ----
        _menu = new MenuStrip { Font = Font };
        var file = new ToolStripMenuItem("&File");
        _miOpenImg = Mi("Open disk image…", (_, _) => _ = BrowseImageAsync(), Keys.Control | Keys.O);
        _miSave = Mi("Save session…", (_, _) => _ = SaveSessionAsync(), Keys.Control | Keys.S);
        _miLoad = Mi("Load session…", (_, _) => _ = LoadSessionAsync());
        _miExport = Mi("Export file list to CSV…", (_, _) => _ = ExportCsvAsync());
        file.DropDownItems.AddRange(new ToolStripItem[] { _miOpenImg, new ToolStripSeparator(), _miSave, _miLoad, _miExport,
            new ToolStripSeparator(), Mi("Exit", (_, _) => Close(), Keys.Alt | Keys.F4) });

        var edit = new ToolStripMenuItem("&Edit");
        edit.DropDownItems.AddRange(new ToolStripItem[]
        {
            Mi("Find…", (_, _) => FocusSearch(), Keys.Control | Keys.F),
            new ToolStripSeparator(),
            Mi("Check all shown", (_, _) => CmdCheckShown(true)),
            Mi("Uncheck all shown", (_, _) => CmdCheckShown(false)),
            Mi("Invert shown", (_, _) => CmdInvertShown()),
            Mi("Uncheck everything", (_, _) => CmdUncheckEverything()),
            Mi("Check all files of the selected type everywhere", (_, _) => CmdCheckSameType()),
        });

        var scan = new ToolStripMenuItem("&Scan");
        _miQuick = Mi("Quick scan", (_, _) => _ = QuickScanAsync(), Keys.F6);
        _miDeep = Mi("Deep scan", (_, _) => _ = DeepScanAsync(), Keys.F7);
        _miPause = Mi("Pause", (_, _) => TogglePause(), Keys.F8);
        _miStop = Mi("Stop", (_, _) => StopActive(), Keys.F9);
        _miCarve = Mi("Carving file types…", (_, _) => ChooseCarveTypes());
        scan.DropDownItems.AddRange(new ToolStripItem[] { _miQuick, _miDeep, _miPause, _miStop, new ToolStripSeparator(), _miCarve });

        var tools = new ToolStripMenuItem("&Tools");
        _miImage = Mi("Create disk image…", (_, _) => CreateDiskImage());
        _miQuality = Mi("Check recoverability of checked files", (_, _) => _ = CheckQualityAsync());
        _miRefresh = Mi("Refresh drives", (_, _) => _ = RefreshDevicesAsync(), Keys.F5);
        _miRecover = Mi("Recover checked files…", (_, _) => _ = RecoverCheckedAsync(), Keys.Control | Keys.R);
        tools.DropDownItems.AddRange(new ToolStripItem[] { _miRecover, _miImage, _miQuality, new ToolStripSeparator(), _miRefresh });
        BuildRestoreMenu(tools);

        var help = new ToolStripMenuItem("&Help");
        help.DropDownItems.AddRange(new ToolStripItem[]
        {
            Mi("Recovery tips", (_, _) => HelpForm.ShowTips(this), Keys.F1),
            Mi("About", (_, _) => HelpForm.ShowAbout(this)),
        });
        _menu.Items.AddRange(new ToolStripItem[] { file, edit, scan, tools, help });

        // ---- tool strip ----
        _tool = new ToolStrip { Font = Font, GripStyle = ToolStripGripStyle.Hidden, ImageScalingSize = new Size(16, 16) };
        _srcCombo = new ToolStripComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 420, AutoSize = false, ToolTipText = "Drive or disk image to recover from" };
        _srcCombo.ComboBox.DropDownWidth = 640;
        _srcCombo.SelectedIndexChanged += OnSourceChanged;
        _btnRefresh = new ToolStripButton("⟳ Refresh") { ToolTipText = "Refresh the drive list (F5)" };
        _btnRefresh.Click += (_, _) => _ = RefreshDevicesAsync();
        _btnOpenImg = new ToolStripButton("📂 Open image…") { ToolTipText = "Open a disk image file as the source" };
        _btnOpenImg.Click += (_, _) => _ = BrowseImageAsync();
        _scopeCombo = new ToolStripComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 220, AutoSize = false, ToolTipText = "Part of the device to scan" };
        _scopeCombo.ComboBox.DropDownWidth = 520;
        _btnQuick = new ToolStripButton("⚡ Quick Scan") { ToolTipText = "Read the file system(s): fast, finds existing and recently deleted files" };
        _btnQuick.Click += (_, _) => _ = QuickScanAsync();
        _btnDeep = new ToolStripButton("🔍 Deep Scan") { ToolTipText = "Search the whole area for lost files and file signatures: slow but thorough" };
        _btnDeep.Click += (_, _) => _ = DeepScanAsync();
        _btnPause = new ToolStripButton("⏸ Pause");
        _btnPause.Click += (_, _) => TogglePause();
        _btnStop = new ToolStripButton("⏹ Stop");
        _btnStop.Click += (_, _) => StopActive();
        _btnRecover = new ToolStripButton("💾 Recover Checked…") { ToolTipText = "Copy the checked files to a folder on a DIFFERENT drive" };
        _btnRecover.Click += (_, _) => _ = RecoverCheckedAsync();
        _btnImage = new ToolStripButton("🖴 Disk Image…") { ToolTipText = "Make a sector-by-sector copy of the source (recommended for failing drives)" };
        _btnImage.Click += (_, _) => CreateDiskImage();
        _tool.Items.AddRange(new ToolStripItem[]
        {
            new ToolStripLabel("Source:"), _srcCombo, _btnRefresh, _btnOpenImg, new ToolStripSeparator(),
            new ToolStripLabel("Scan:"), _scopeCombo, _btnQuick, _btnDeep, _btnPause, _btnStop, new ToolStripSeparator(),
            _btnRecover, _btnImage,
        });

        // ---- banner ----
        _banner = new Panel { Dock = DockStyle.Top, Height = 34, Visible = false, Padding = new Padding(8, 3, 4, 3), BackColor = Color.FromArgb(255, 244, 191) };
        _bannerText = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = false };
        _bannerBtn = new Button { Dock = DockStyle.Right, AutoSize = true, Text = "Restart as administrator", FlatStyle = FlatStyle.System, Visible = false, Name = "BannerButton" };
        _bannerBtn.Click += (_, _) => { if (_bannerBtn.Tag as string == "restore") _ = RestoreTableAsync(); else RestartAsAdmin(); };
        _bannerClose = new Button { Dock = DockStyle.Right, Text = "✕", Width = 30, FlatStyle = FlatStyle.Flat, Visible = false };
        _bannerClose.FlatAppearance.BorderSize = 0;
        _bannerClose.Click += (_, _) => { DismissBanner(); UpdateBanner(); };
        _banner.Resize += (_, _) => FitBannerHeight();
        _banner.Controls.Add(_bannerText);
        _banner.Controls.Add(_bannerBtn);
        _banner.Controls.Add(_bannerClose);

        // ---- body ----
        _split = new SplitContainer { Dock = DockStyle.Fill, FixedPanel = FixedPanel.None };
        _split2 = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
        _tree = BuildTree();
        _split.Panel1.Controls.Add(_tree);
        _list = BuildList();
        var filterBar = BuildFilterBar();
        _split2.Panel1.Controls.Add(_list);
        _split2.Panel1.Controls.Add(filterBar);
        _preview = new PreviewPanel { Dock = DockStyle.Fill };
        _split2.Panel2.Controls.Add(_preview);
        _split.Panel2.Controls.Add(_split2);

        // ---- status ----
        _status = new StatusStrip { Font = Font };
        _stPhase = new ToolStripStatusLabel("Ready") { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
        _stProgress = new ToolStripProgressBar { Style = ProgressBarStyle.Continuous, Minimum = 0, Maximum = 1000, AutoSize = false, Width = 160 };
        _stPercent = new ToolStripStatusLabel("") { AutoSize = false, Width = 56, TextAlign = ContentAlignment.MiddleRight };
        _stSpeed = new ToolStripStatusLabel("") { AutoSize = false, Width = 90, TextAlign = ContentAlignment.MiddleRight };
        _stEta = new ToolStripStatusLabel("") { AutoSize = false, Width = 80, TextAlign = ContentAlignment.MiddleRight };
        _stFound = new ToolStripStatusLabel("0 files") { BorderSides = ToolStripStatusLabelBorderSides.Left };
        _stChecked = new ToolStripStatusLabel("Checked: 0 files, 0 B") { BorderSides = ToolStripStatusLabelBorderSides.Left };
        _status.Items.AddRange(new ToolStripItem[] { _stPhase, _stProgress, _stPercent, _stSpeed, _stEta, _stFound, _stChecked });

        // ---- log ----
        _logPanel = new Panel { Dock = DockStyle.Bottom, Height = 24 };
        _logBox = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, MaxLength = int.MaxValue, ScrollBars = ScrollBars.Vertical, Font = new Font("Consolas", 9F), BackColor = SystemColors.Window, Visible = false };
        _logToggle = new Button { Dock = DockStyle.Top, Height = 24, Text = "▸ Activity log", TextAlign = ContentAlignment.MiddleLeft, FlatStyle = FlatStyle.Flat };
        _logToggle.FlatAppearance.BorderSize = 0;
        _logToggle.Click += (_, _) => ToggleLog();
        _logPanel.Controls.Add(_logBox);
        _logPanel.Controls.Add(_logToggle);

        Controls.Add(_split);
        Controls.Add(_logPanel);
        Controls.Add(_status);
        Controls.Add(_banner);
        Controls.Add(_tool);
        Controls.Add(_menu);
        MainMenuStrip = _menu;
        ResumeLayout(true);
    }

    private void ApplyDpiSizes()
    {
        // Sizes that are not scaled by AutoScaleMode (ListView columns, splitters) are set once the DPI is known.
        int[] widths = { 280, 80, 90, 130, 130, 100, 100, 100, 320, 120 };
        for (int i = 0; i < _list.Columns.Count && i < widths.Length; i++) _list.Columns[i].Width = LogicalToDeviceUnits(widths[i]);
    }

    private void SetupSplitters()
    {
        try
        {
            _split.SplitterDistance = Math.Max(120, (int)(_split.Width * 0.28));
            _split2.SplitterDistance = Math.Max(120, (int)(_split2.Height * 0.58));
        }
        catch (ArgumentException) { /* window too small: keep defaults */ }
        catch (InvalidOperationException) { }
        catch (System.Runtime.InteropServices.ExternalException) { /* GDI+ unavailable (e.g. UAC secure desktop active): keep defaults */ }
    }

    private void ToggleLog()
    {
        _logOpen = !_logOpen;
        _logBox.Visible = _logOpen;
        _logToggle.Text = (_logOpen ? "▾ " : "▸ ") + "Activity log";
        _logPanel.Height = LogicalToDeviceUnits(_logOpen ? 150 : 24);
        if (_logOpen) { _logBox.SelectionStart = _logBox.TextLength; _logBox.ScrollToCaret(); }
    }

    private void FocusSearch()
    {
        _fSearch.Focus();
        _fSearch.SelectAll();
    }

    // ------------------------------------------------------------------ closing

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (_tableWriteRunning)
        {
            // never interrupt the few sectors of a partition-table write: the app could be closed half-way
            MessageBox.Show(this, "OpenSalvage is writing the partition table right now. Closing now could leave the disk half-written.\r\n\r\nWait a few seconds, then close again.",
                "OpenSalvage", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            e.Cancel = true;
            return;
        }
        if (!_closeApproved && AnyOperationRunning)
        {
            if (MessageBox.Show(this, "An operation is still running. Stop it and exit?", "OpenSalvage",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            {
                e.Cancel = true;
                return;
            }
            e.Cancel = true;
            _ = CloseAfterStopAsync();
            return;
        }
        if (!e.Cancel)
        {
            _closing = true;
            _timer.Stop(); _previewTimer.Stop(); _filterTimer.Stop();
            try { _preview.Clear(); } catch (ObjectDisposedException) { }
            try { _probeCtl?.Cancel(); } catch (ObjectDisposedException) { }
            try { _reader?.Dispose(); } catch (Exception) { }
            _reader = null;
        }
        base.OnFormClosing(e);
    }

    private async Task CloseAfterStopAsync()
    {
        _primary?.Ctl.Cancel();
        _secondary?.Ctl.Cancel();
        var tasks = new List<Task>();
        if (_primary?.Task is Task t1) tasks.Add(t1);
        if (_secondary?.Task is Task t2) tasks.Add(t2);
        if (tasks.Count > 0) await Task.WhenAny(Task.WhenAll(tasks), Task.Delay(5000));
        _closeApproved = true;
        Close();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _icons?.Dispose();
            _checkImages?.Dispose();
            _timer?.Dispose(); _previewTimer?.Dispose(); _filterTimer?.Dispose();
        }
        base.Dispose(disposing);
    }

    // ------------------------------------------------------------------ timer

    private void OnTick(object? sender, EventArgs e)
    {
        if (_closing || _inTick) return;
        _inTick = true;
        try
        {
            DrainLogs();
            IngestTick();
            MaybeRefreshRows();
            MaybeRefreshTreeStates();
            UpdateStatusStrip();
            UpdateUiState();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // never raise a modal error box every 200 ms; log each distinct message once
            if (ex.Message != _lastTickError)
            {
                _lastTickError = ex.Message;
                try { Log("Internal UI update error: " + ex); } catch (Exception) { }
            }
        }
        finally { _inTick = false; }
    }

    private bool _inTick;
    private string? _lastTickError;

    private int _logLines;

    private void DrainLogs()
    {
        var sb = (System.Text.StringBuilder?)null;
        foreach (var op in new[] { _primary, _secondary })
        {
            if (op == null) continue;
            int n = 0;
            while (n++ < 400 && op.Status.Log.TryDequeue(out var line))
            {
                sb ??= new System.Text.StringBuilder();
                sb.Append(line).Append("\r\n");
                _logLines++;
            }
        }
        if (sb != null) AppendLog(sb.ToString(), false);
    }

    private void Log(string message) => AppendLog($"{DateTime.Now:HH:mm:ss}  {message}\r\n", true);

    private void AppendLog(string text, bool counted)
    {
        if (counted) _logLines += text.Count(c => c == '\n');
        _logBox.AppendText(text);
        if (_logLines > 2200)
        {
            // keep the newest ~2000 lines
            var lines = _logBox.Lines;
            int drop = Math.Max(0, lines.Length - 2000);
            if (drop > 0)
            {
                _logBox.Lines = lines[drop..];
                _logLines = lines.Length - drop;
                _logBox.SelectionStart = _logBox.TextLength;
                _logBox.ScrollToCaret();
            }
        }
    }
}
