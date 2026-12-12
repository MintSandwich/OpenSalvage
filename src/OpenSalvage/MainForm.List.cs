using System.Runtime.InteropServices;
using OpenSalvage.Core;

namespace OpenSalvage;

internal sealed class UiListView : ListView
{
    public UiListView()
    {
        DoubleBuffered = true;
    }
}

internal static class UiNative
{
    [StructLayout(LayoutKind.Sequential)]
    private struct LVITEM
    {
        public uint mask;
        public int iItem;
        public int iSubItem;
        public uint state;
        public uint stateMask;
        public IntPtr pszText;
        public int cchTextMax;
        public int iImage;
        public IntPtr lParam;
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, ref LVITEM lParam);

    private const int LVM_SETITEMSTATE = 0x102B;
    private const uint LVIS_SELECTED = 2;

    /// <summary>Selects or deselects every row of a (virtual) list view in one message.</summary>
    public static void SetAllSelected(ListView lv, bool selected)
    {
        if (!lv.IsHandleCreated) return;
        var item = new LVITEM { stateMask = LVIS_SELECTED, state = selected ? LVIS_SELECTED : 0 };
        SendMessage(lv.Handle, LVM_SETITEMSTATE, (IntPtr)(-1), ref item);
    }
}

public sealed partial class MainForm
{
    private static readonly string[] ColNames = { "Name", "Size", "Type", "Modified", "Created", "Status", "Quality", "Source", "Path", "Offset" };

    private List<RecoveredItem> _rows = new();
    private UiFilter _filter = UiFilter.None;
    private int _sortCol;
    private bool _sortAsc = true;
    private bool _rowsDirty, _suppressSel;
    private long _lastRowsRefresh;
    private int _buildGen, _buildRunning;
    private CancellationTokenSource? _buildCts;
    private long? _pendingSelectId;

    private UiListView BuildList()
    {
        var lv = new UiListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            VirtualMode = true,
            FullRowSelect = true,
            HideSelection = false,
            MultiSelect = true,
            AllowColumnReorder = true,
            SmallImageList = _icons.Images,
            StateImageList = _checkImages,
            Font = Font,
        };
        for (int i = 0; i < ColNames.Length; i++)
        {
            var ch = new ColumnHeader { Text = ColNames[i], Width = 100 };
            if (i == 1) ch.TextAlign = HorizontalAlignment.Right;
            lv.Columns.Add(ch);
        }
        lv.RetrieveVirtualItem += OnRetrieveVirtualItem;
        lv.SearchForVirtualItem += OnSearchVirtualItem;
        lv.ColumnClick += OnListColumnClick;
        lv.SelectedIndexChanged += (_, _) => OnListSelectionChanged();
        lv.VirtualItemsSelectionRangeChanged += (_, _) => OnListSelectionChanged();
        lv.MouseDown += OnListMouseDown;
        lv.MouseDoubleClick += OnListMouseDoubleClick;
        lv.KeyDown += OnListKeyDown;
        lv.ContextMenuStrip = MakeContext(SelectedRows);
        UpdateSortHeaders(lv);
        return lv;
    }

    private void UpdateSortHeaders(ListView lv)
    {
        for (int i = 0; i < lv.Columns.Count && i < ColNames.Length; i++)
            lv.Columns[i].Text = ColNames[i] + (i == _sortCol ? (_sortAsc ? "  ▲" : "  ▼") : "");
    }

    // ------------------------------------------------------------------ virtual items

    private static Color RowColor(RecoveredItem it)
    {
        if (!it.IsDirectory && it.Quality is Recoverability.Overwritten or Recoverability.Zeroed or Recoverability.NoData) return Color.Gray;
        if (it.Source == FileSource.Carved) return Color.DarkBlue;
        if (it.IsDeleted && it.Source != FileSource.Virtual) return Color.DarkRed;
        return SystemColors.WindowText;
    }

    private ListViewItem MakeListItem(RecoveredItem it)
    {
        var lvi = new ListViewItem(it.Name, _icons.GetIndex(it)) { Tag = it };
        lvi.StateImageIndex = DisplayState(it);
        lvi.ForeColor = RowColor(it);
        lvi.SubItems.Add(it.IsDirectory ? "" : Fmt.Size(it.Size));
        lvi.SubItems.Add(UiText.TypeOf(it));
        lvi.SubItems.Add(UiText.DateOf(it.ModifiedUtcTicks));
        lvi.SubItems.Add(UiText.DateOf(it.CreatedUtcTicks));
        lvi.SubItems.Add(UiText.StatusOf(it));
        lvi.SubItems.Add(it.IsDirectory ? "" : UiText.QualityOf(it.Quality));
        lvi.SubItems.Add(UiText.SourceOf(it.Source));
        lvi.SubItems.Add(_session.GetPath(it));
        long off = it.FirstDataOffset;
        lvi.SubItems.Add(off >= 0 ? "0x" + off.ToString("X") : "");
        return lvi;
    }

    private void OnRetrieveVirtualItem(object? sender, RetrieveVirtualItemEventArgs e)
    {
        var rows = _rows;
        if (e.ItemIndex < 0 || e.ItemIndex >= rows.Count)
        {
            e.Item = new ListViewItem(new string[ColNames.Length]);
            return;
        }
        e.Item = MakeListItem(rows[e.ItemIndex]);
    }

    private void OnSearchVirtualItem(object? sender, SearchForVirtualItemEventArgs e)
    {
        var rows = _rows;
        string text = e.Text ?? "";
        if (rows.Count == 0 || text.Length == 0) { e.Index = -1; return; }
        int start = Math.Clamp(e.StartIndex, 0, rows.Count - 1);
        int limit = Math.Min(rows.Count, 200_000);
        for (int k = 0; k < limit; k++)
        {
            int i = (start + k) % rows.Count;
            if (rows[i].Name.StartsWith(text, StringComparison.OrdinalIgnoreCase)) { e.Index = i; return; }
        }
        e.Index = -1;
    }

    // ------------------------------------------------------------------ rows

    private List<RecoveredItem> SelectedRows()
    {
        var res = new List<RecoveredItem>();
        var rows = _rows;
        foreach (int i in _list.SelectedIndices)
            if (i >= 0 && i < rows.Count) res.Add(rows[i]);
        return res;
    }

    private void MaybeRefreshRows()
    {
        if (!_rowsDirty || _buildRunning > 0) return;
        long gap = _model.All.Count > 200_000 ? 3000 : _model.All.Count > 30_000 ? 1500 : 500;
        if (Environment.TickCount64 - _lastRowsRefresh < gap) return;
        RefreshRows(true);
    }

    private void RefreshRows(bool keepSelection)
    {
        _rowsDirty = false;
        _lastRowsRefresh = Environment.TickCount64;
        int gen = ++_buildGen;
        var node = _curNode;
        var filter = _filter;
        int col = _sortCol;
        bool asc = _sortAsc;
        var model = _model;
        var session = _session;
        Func<RecoveredItem, string> pathOf = it => session.GetPath(it);
        if (model.All.Count <= 30_000)
        {
            InstallRows(model.BuildRows(node, filter, col, asc, pathOf, CancellationToken.None), keepSelection);
            return;
        }
        _ = BuildRowsAsync(model, node, filter, col, asc, pathOf, keepSelection, gen);
    }

    private async Task BuildRowsAsync(UiResultsModel model, RecoveredItem? node, UiFilter filter, int col, bool asc,
                                      Func<RecoveredItem, string> pathOf, bool keep, int gen)
    {
        _buildRunning++;
        _fBusy.Visible = true;
        var cts = new CancellationTokenSource();
        _buildCts?.Cancel();
        _buildCts = cts;
        try
        {
            var rows = await Task.Run(() => model.BuildRows(node, filter, col, asc, pathOf, cts.Token));
            if (gen == _buildGen && !_closing && ReferenceEquals(model, _model)) InstallRows(rows, keep);
        }
        catch (OperationCanceledException) { /* superseded by a newer request */ }
        catch (Exception ex)
        {
            if (gen == _buildGen && !_closing) Log("Filtering failed: " + ex.Message);
        }
        finally
        {
            _buildRunning--;
            if (_buildRunning <= 0) { _buildRunning = 0; _fBusy.Visible = false; }
        }
    }

    private void InstallRows(List<RecoveredItem> rows, bool keep)
    {
        List<long>? keepIds = null;
        if (keep && _list.SelectedIndices.Count > 0 && _list.SelectedIndices.Count <= 20)
        {
            keepIds = new List<long>();
            var old = _rows;
            foreach (int i in _list.SelectedIndices) if (i >= 0 && i < old.Count) keepIds.Add(old[i].Id);
        }
        bool hadSelection = _list.SelectedIndices.Count > 0;
        _suppressSel = true;
        try
        {
            _list.BeginUpdate();
            if (hadSelection) UiNative.SetAllSelected(_list, false);
            _rows = rows;
            _list.VirtualListSize = rows.Count;
            if (keepIds != null && keepIds.Count > 0)
            {
                var want = new HashSet<long>(keepIds);
                int found = 0;
                for (int i = 0; i < rows.Count && found < want.Count; i++)
                    if (want.Contains(rows[i].Id)) { _list.SelectedIndices.Add(i); found++; }
            }
            if (_pendingSelectId is long pid)
            {
                _pendingSelectId = null;
                int idx = rows.FindIndex(r => r.Id == pid);
                if (idx >= 0)
                {
                    _list.SelectedIndices.Add(idx);
                    _list.EnsureVisible(idx);
                    keep = false;
                    hadSelection = true;
                }
            }
            else if (!keep && rows.Count > 0) _list.EnsureVisible(0);
        }
        finally
        {
            _list.EndUpdate();
            _suppressSel = false;
        }
        _list.Invalidate();
        _fCount.Text = $"Showing {rows.Count:N0} items" + (_filter.Active ? " (filtered)" : "");
        bool selectionSame = keep && (keepIds != null || !hadSelection);
        if (!selectionSame) { _previewTimer.Stop(); _previewTimer.Start(); }
    }

    // ------------------------------------------------------------------ events

    private void OnListColumnClick(object? sender, ColumnClickEventArgs e)
    {
        if (e.Column == _sortCol) _sortAsc = !_sortAsc;
        else { _sortCol = e.Column; _sortAsc = true; }
        UpdateSortHeaders(_list);
        RefreshRows(true);
    }

    private void OnListSelectionChanged()
    {
        if (_suppressSel) return;
        _previewTimer.Stop();
        _previewTimer.Start();
    }

    private void OnPreviewTimer(object? sender, EventArgs e)
    {
        _previewTimer.Stop();
        if (_closing) return;
        var rows = _rows;
        if (_list.SelectedIndices.Count == 1)
        {
            int i = _list.SelectedIndices[0];
            if (i >= 0 && i < rows.Count)
            {
                var it = rows[i];
                _preview.ShowItem(_reader, it, _session.GetPath(it));
                return;
            }
        }
        if (_list.SelectedIndices.Count == 0 && _curNode != null) _preview.ShowItem(_reader, _curNode, _session.GetPath(_curNode));
        else _preview.Clear();
    }

    private void OnListMouseDown(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        var hit = _list.HitTest(e.Location);
        if (hit.Item?.Tag is not RecoveredItem it || hit.Location != ListViewHitTestLocations.StateImage) return;
        var sel = SelectedRows();
        bool inSelection = sel.Count > 1 && sel.Any(s => s.Id == it.Id);
        ToggleItem(it, inSelection ? sel : null);
    }

    private void OnListMouseDoubleClick(object? sender, MouseEventArgs e)
    {
        var hit = _list.HitTest(e.Location);
        if (hit.Item?.Tag is RecoveredItem it && hit.Location != ListViewHitTestLocations.StateImage) OpenRow(it);
    }

    private void OpenRow(RecoveredItem it)
    {
        if (it.IsDirectory) RevealInTree(it, false);
        else { _previewTimer.Stop(); _preview.ShowItem(_reader, it, _session.GetPath(it)); }
    }

    private void OnListKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Control && e.KeyCode == Keys.A)
        {
            UiNative.SetAllSelected(_list, true);
            e.Handled = e.SuppressKeyPress = true;
        }
        else if (e.KeyCode == Keys.Space)
        {
            var sel = SelectedRows();
            if (sel.Count > 0) ToggleItem(sel[0], sel);
            e.Handled = e.SuppressKeyPress = true;
        }
        else if (e.KeyCode == Keys.Enter)
        {
            var sel = SelectedRows();
            if (sel.Count >= 1) OpenRow(sel[0]);
            e.Handled = e.SuppressKeyPress = true;
        }
    }

    // ------------------------------------------------------------------ context menu and check commands

    private ContextMenuStrip MakeContext(Func<List<RecoveredItem>> targets)
    {
        var menu = new ContextMenuStrip { Font = Font };
        var recover = new ToolStripMenuItem("Recover…");
        var preview = new ToolStripMenuItem("Preview");
        var check = new ToolStripMenuItem("Check");
        var uncheck = new ToolStripMenuItem("Uncheck");
        var checkExt = new ToolStripMenuItem("Check all files of this type");
        var copyName = new ToolStripMenuItem("Copy name");
        var copyPath = new ToolStripMenuItem("Copy full path");
        var show = new ToolStripMenuItem("Show in tree");
        recover.Click += (_, _) => { var t = targets(); if (t.Count > 0) _ = RecoverAsync(t); };
        preview.Click += (_, _) => { var t = targets(); if (t.Count > 0) OpenPreview(t[0]); };
        check.Click += (_, _) => ApplyCheck(targets(), true);
        uncheck.Click += (_, _) => ApplyCheck(targets(), false);
        checkExt.Click += (_, _) => { var t = targets().FirstOrDefault(x => !x.IsDirectory); if (t != null) CheckSameType(t.Extension); };
        copyName.Click += (_, _) => CopyText(string.Join("\r\n", targets().Select(x => x.Name)));
        copyPath.Click += (_, _) => CopyText(string.Join("\r\n", targets().Select(x => _session.GetPath(x))));
        show.Click += (_, _) => { var t = targets(); if (t.Count > 0) RevealInTree(t[0], true); };
        menu.Items.AddRange(new ToolStripItem[] { recover, preview, new ToolStripSeparator(), check, uncheck, checkExt,
            new ToolStripSeparator(), copyName, copyPath, show });
        menu.Opening += (_, e) =>
        {
            var t = targets();
            if (t.Count == 0) { e.Cancel = true; return; }
            recover.Enabled = _reader != null;
            var firstFile = t.FirstOrDefault(x => !x.IsDirectory);
            checkExt.Visible = firstFile != null;
            if (firstFile != null)
                checkExt.Text = firstFile.Extension.Length > 0 ? $"Check all \".{firstFile.Extension}\" files" : "Check all files without extension";
            show.Enabled = t[0].ParentId >= 0 || t[0].IsDirectory;
        };
        return menu;
    }

    private void OpenPreview(RecoveredItem it)
    {
        _previewTimer.Stop();
        _preview.ShowItem(_reader, it, _session.GetPath(it));
    }

    private static void CopyText(string text)
    {
        if (text.Length == 0) return;
        try { Clipboard.SetText(text); }
        catch (System.Runtime.InteropServices.ExternalException) { /* clipboard busy */ }
    }

    private void CmdCheckShown(bool v) => ApplyCheck(_rows, v);

    private void CmdInvertShown()
    {
        foreach (var it in _rows) _model.SetCheckedTree(it, DisplayState(it) != 1);
        AfterCheckChanged();
    }

    private void CmdUncheckEverything()
    {
        _model.UncheckAll();
        AfterCheckChanged();
    }

    private void CmdCheckSameType()
    {
        var f = SelectedRows().FirstOrDefault(x => !x.IsDirectory);
        if (f == null) { Info("Select a file first; every file with the same extension will be checked."); return; }
        CheckSameType(f.Extension);
    }

    private void CheckSameType(string ext)
    {
        int n = _model.CheckByExtension(ext, true);
        Log(ext.Length > 0 ? $"Checked {n:N0} \".{ext}\" files." : $"Checked {n:N0} files without extension.");
        AfterCheckChanged();
    }
}
