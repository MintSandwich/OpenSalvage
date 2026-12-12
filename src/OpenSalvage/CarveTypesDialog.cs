// M8 — choose which file types the deep scan carves.
using OpenSalvage.Core;
using OpenSalvage.Core.Carving;

namespace OpenSalvage;

public sealed class CarveTypesDialog : Form
{
    private readonly List<CarveTypeInfo> _types = new();
    private readonly HashSet<string> _checked = new(StringComparer.OrdinalIgnoreCase);
    private readonly TreeView _tree = new();
    private readonly TextBox _search = new();
    private readonly Label _count = new();
    private readonly Button _ok = new(), _cancel = new(), _all = new(), _none = new();
    private bool _updating;

    /// <summary>Checked extensions, or null when every type is checked (= all).</summary>
    public HashSet<string>? Selected { get; private set; }

    public CarveTypesDialog(IReadOnlySet<string>? current)
    {
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Segoe UI", 9f);
        Text = "File types to search for";
        FormBorderStyle = FormBorderStyle.Sizable;
        MinimizeBox = false; MaximizeBox = false; ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(460, 560);
        MinimumSize = new Size(380, 400);
        Padding = new Padding(10);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in Carver.SupportedTypes)
            if (t != null && !string.IsNullOrEmpty(t.Extension) && seen.Add(t.Extension)) _types.Add(t);
        if (current == null) foreach (var t in _types) _checked.Add(t.Extension);
        else foreach (var t in _types) if (current.Contains(t.Extension)) _checked.Add(t.Extension);

        var intro = new Label
        {
            Dock = DockStyle.Top, AutoSize = false, Height = 40,
            Text = "Deep scan can find files by their content, even without file names. Tick the types you want. Fewer types scan slightly faster and give a shorter list.",
        };
        var searchRow = new TableLayoutPanel { Dock = DockStyle.Top, Height = 30, ColumnCount = 2, RowCount = 1 };
        searchRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        searchRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        searchRow.Controls.Add(new Label { Text = "Search:", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, 6, 0) }, 0, 0);
        _search.Dock = DockStyle.Fill;
        _search.TextChanged += (_, _) => Rebuild();
        searchRow.Controls.Add(_search, 1, 0);

        _tree.Dock = DockStyle.Fill;
        _tree.CheckBoxes = true;
        _tree.HideSelection = false;
        _tree.ShowLines = true;
        _tree.AfterCheck += OnAfterCheck;

        _count.AutoSize = true; _count.Margin = new Padding(0, 6, 12, 0);
        _all.Text = "All"; _none.Text = "None"; _ok.Text = "OK"; _cancel.Text = "Cancel";
        foreach (var b in new[] { _all, _none, _ok, _cancel }) { b.AutoSize = true; b.MinimumSize = new Size(75, 28); }
        _all.Click += (_, _) => SetAll(true);
        _none.Click += (_, _) => SetAll(false);
        _ok.Click += (_, _) => Accept();
        _cancel.DialogResult = DialogResult.Cancel;
        AcceptButton = _ok; CancelButton = _cancel;

        var bottom = new TableLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, ColumnCount = 5, RowCount = 1, Padding = new Padding(0, 8, 0, 0) };
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bottom.Controls.Add(_all, 0, 0);
        bottom.Controls.Add(_none, 1, 0);
        bottom.Controls.Add(_count, 2, 0);
        bottom.Controls.Add(_ok, 3, 0);
        bottom.Controls.Add(_cancel, 4, 0);

        Controls.Add(_tree);
        Controls.Add(bottom);
        Controls.Add(searchRow);
        Controls.Add(intro);
        _tree.BringToFront();

        Rebuild();
    }

    private void Rebuild()
    {
        string q = _search.Text.Trim();
        _updating = true;
        _tree.BeginUpdate();
        try
        {
            _tree.Nodes.Clear();
            var groups = new SortedDictionary<int, List<CarveTypeInfo>>();
            foreach (var t in _types)
            {
                if (q.Length > 0 && t.Extension.Contains(q, StringComparison.OrdinalIgnoreCase) == false &&
                    (t.Description ?? "").Contains(q, StringComparison.OrdinalIgnoreCase) == false) continue;
                int key = (int)t.Category;
                if (!groups.TryGetValue(key, out var l)) groups[key] = l = new List<CarveTypeInfo>();
                l.Add(t);
            }
            foreach (var (key, list) in groups)
            {
                list.Sort((a, b) => string.Compare(a.Extension, b.Extension, StringComparison.OrdinalIgnoreCase));
                var cat = new TreeNode($"{FileTypes.CategoryName((FileCategory)key)} ({list.Count})") { Tag = null };
                bool all = true;
                foreach (var t in list)
                {
                    bool on = _checked.Contains(t.Extension);
                    all &= on;
                    cat.Nodes.Add(new TreeNode($".{t.Extension} — {t.Description}") { Tag = t.Extension, Checked = on });
                }
                cat.Checked = all;
                _tree.Nodes.Add(cat);
                if (q.Length > 0) cat.Expand();
            }
        }
        finally { _tree.EndUpdate(); _updating = false; }
        UpdateCount();
    }

    private void OnAfterCheck(object? sender, TreeViewEventArgs e)
    {
        if (_updating || e.Node == null) return;
        _updating = true;
        try
        {
            var n = e.Node;
            if (n.Tag is string ext)
            {
                if (n.Checked) _checked.Add(ext); else _checked.Remove(ext);
                var p = n.Parent;
                if (p != null)
                {
                    bool all = true;
                    foreach (TreeNode c in p.Nodes) if (!c.Checked) { all = false; break; }
                    p.Checked = all;
                }
            }
            else
            {
                foreach (TreeNode c in n.Nodes)
                {
                    c.Checked = n.Checked;
                    if (c.Tag is string x) { if (n.Checked) _checked.Add(x); else _checked.Remove(x); }
                }
            }
        }
        finally { _updating = false; }
        UpdateCount();
    }

    private void SetAll(bool on)
    {
        // applies to everything currently listed (respects the search filter)
        _updating = true;
        try
        {
            foreach (TreeNode cat in _tree.Nodes)
            {
                cat.Checked = on;
                foreach (TreeNode c in cat.Nodes)
                {
                    c.Checked = on;
                    if (c.Tag is string x) { if (on) _checked.Add(x); else _checked.Remove(x); }
                }
            }
        }
        finally { _updating = false; }
        UpdateCount();
    }

    private void UpdateCount()
    {
        _count.Text = $"{_checked.Count} of {_types.Count} types selected";
        _ok.Enabled = _checked.Count > 0;
    }

    private void Accept()
    {
        if (_checked.Count == 0) return;
        Selected = _checked.Count >= _types.Count ? null : new HashSet<string>(_checked, StringComparer.OrdinalIgnoreCase);
        DialogResult = DialogResult.OK;
        Close();
    }
}
