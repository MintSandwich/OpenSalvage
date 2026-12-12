using OpenSalvage.Core;

namespace OpenSalvage;

public sealed partial class MainForm
{
    private static readonly FileCategory[] FilterCats =
    {
        FileCategory.Image, FileCategory.Video, FileCategory.Audio, FileCategory.Document, FileCategory.Archive,
        FileCategory.Email, FileCategory.Database, FileCategory.Executable, FileCategory.Text, FileCategory.Other,
    };

    private TextBox _fSearch = null!, _fMin = null!, _fMax = null!;
    private ComboBox _fCategory = null!, _fStatus = null!, _fQuality = null!;
    private DateTimePicker _fFrom = null!, _fTo = null!;
    private Button _fClear = null!;
    private Label _fCount = null!, _fBusy = null!;
    private bool _suppressFilter;

    private Label FLabel(string text) =>
        new Label { Text = text, AutoSize = true, Margin = new Padding(8, 7, 2, 0) };

    private ComboBox FCombo(int width, params string[] items)
    {
        var cb = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = width, Margin = new Padding(2, 3, 2, 3) };
        cb.Items.AddRange(items);
        cb.SelectedIndex = 0;
        cb.SelectedIndexChanged += (_, _) => FilterChanged();
        return cb;
    }

    private FlowLayoutPanel BuildFilterBar()
    {
        var bar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Padding = new Padding(4, 2, 4, 2),
        };
        _fSearch = new TextBox { Width = 210, PlaceholderText = "Search names… (* ? wildcards)", Margin = new Padding(2, 3, 2, 3) };
        _fSearch.TextChanged += (_, _) => FilterChanged();
        var cats = new List<string> { "All types" };
        foreach (var c in FilterCats) cats.Add(FileTypes.CategoryName(c));
        _fCategory = FCombo(110, cats.ToArray());
        _fStatus = FCombo(120, "All status", "Deleted only", "Existing only", "Carved only", "Lost (old MFT) only");
        _fMin = new TextBox { Width = 64, Margin = new Padding(2, 3, 2, 3) };
        _fMax = new TextBox { Width = 64, Margin = new Padding(2, 3, 2, 3) };
        _fMin.TextChanged += (_, _) => FilterChanged();
        _fMax.TextChanged += (_, _) => FilterChanged();
        _fFrom = new DateTimePicker { Format = DateTimePickerFormat.Short, ShowCheckBox = true, Checked = false, Width = 112, Margin = new Padding(2, 3, 2, 3) };
        _fTo = new DateTimePicker { Format = DateTimePickerFormat.Short, ShowCheckBox = true, Checked = false, Width = 112, Margin = new Padding(2, 3, 2, 3) };
        _fFrom.ValueChanged += (_, _) => FilterChanged();
        _fTo.ValueChanged += (_, _) => FilterChanged();
        _fFrom.Leave += (_, _) => FilterChanged();
        _fTo.Leave += (_, _) => FilterChanged();
        _fQuality = FCombo(150, "Any quality", "Good only", "Hide overwritten/zeroed/no data");
        _fClear = new Button { Text = "✕ Clear", AutoSize = true, Margin = new Padding(6, 2, 2, 2) };
        _fClear.Click += (_, _) => { ClearFilters(); RefreshRows(false); };
        _fCount = new Label { Text = "Showing 0 items", AutoSize = true, Margin = new Padding(10, 7, 2, 0) };
        _fBusy = new Label { Text = "Filtering…", AutoSize = true, Visible = false, ForeColor = Color.DarkOrange, Margin = new Padding(6, 7, 2, 0) };

        bar.Controls.AddRange(new Control[]
        {
            _fSearch, _fCategory, _fStatus,
            FLabel("Size ≥"), _fMin, FLabel("≤"), _fMax,
            FLabel("Modified from"), _fFrom, FLabel("to"), _fTo,
            _fQuality, _fClear, _fCount, _fBusy,
        });
        return bar;
    }

    private void FilterChanged()
    {
        if (_suppressFilter) return;
        _filterTimer.Stop();
        _filterTimer.Start();
    }

    private void OnFilterTimer(object? sender, EventArgs e)
    {
        _filterTimer.Stop();
        if (_closing) return;
        _filter = ReadFilter();
        RefreshRows(false);
    }

    private long ParseSizeBox(TextBox tb)
    {
        if (string.IsNullOrWhiteSpace(tb.Text)) { tb.BackColor = SystemColors.Window; return -1; }
        if (Fmt.TryParseSize(tb.Text, out long v)) { tb.BackColor = SystemColors.Window; return v; }
        tb.BackColor = Color.FromArgb(255, 200, 200);
        return -1;
    }

    private UiFilter ReadFilter()
    {
        var f = new UiFilter
        {
            Text = _fSearch.Text.Trim(),
            Status = Math.Max(0, _fStatus.SelectedIndex),
            Quality = Math.Max(0, _fQuality.SelectedIndex),
            MinSize = ParseSizeBox(_fMin),
            MaxSize = ParseSizeBox(_fMax),
        };
        int ci = _fCategory.SelectedIndex;
        if (ci > 0 && ci - 1 < FilterCats.Length) f.Category = FilterCats[ci - 1];
        if (_fFrom.ShowCheckBox && _fFrom.Checked)
            f.FromTicks = DateTime.SpecifyKind(_fFrom.Value.Date, DateTimeKind.Local).ToUniversalTime().Ticks;
        if (_fTo.ShowCheckBox && _fTo.Checked)
            f.ToTicks = DateTime.SpecifyKind(_fTo.Value.Date.AddDays(1), DateTimeKind.Local).ToUniversalTime().Ticks;
        return f;
    }

    private void ClearFilters()
    {
        _suppressFilter = true;
        try
        {
            _fSearch.Text = "";
            _fCategory.SelectedIndex = 0;
            _fStatus.SelectedIndex = 0;
            _fQuality.SelectedIndex = 0;
            _fMin.Text = ""; _fMax.Text = "";
            _fMin.BackColor = SystemColors.Window; _fMax.BackColor = SystemColors.Window;
            _fFrom.Checked = false; _fTo.Checked = false;
        }
        finally { _suppressFilter = false; }
        _filterTimer.Stop();
        _filter = UiFilter.None;
    }
}
