using System.Runtime.InteropServices;
using OpenSalvage.Core;

namespace OpenSalvage;

internal sealed class UiTreeView : TreeView
{
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        try { SendMessage(Handle, 0x112C /* TVM_SETEXTENDEDSTYLE */, (IntPtr)0x4 /* TVS_EX_DOUBLEBUFFER */, (IntPtr)0x4); }
        catch (Exception) { }
    }
}

internal sealed class UiTreeTag
{
    public readonly RecoveredItem Item;
    public bool Populated;
    public UiTreeTag(RecoveredItem item) => Item = item;
}

public sealed partial class MainForm
{
    private readonly Dictionary<long, TreeNode> _nodes = new();
    private RecoveredItem? _curNode;
    private bool _treeStatesDirty;
    private long _lastTreeStates;
    private Font? _boldFont;
    private readonly List<RecoveredItem> _drainBuf = new();
    private readonly HashSet<long> _touched = new();

    private UiTreeView BuildTree()
    {
        var t = new UiTreeView
        {
            Dock = DockStyle.Fill,
            HideSelection = false,
            ShowLines = false,
            ShowRootLines = true,
            FullRowSelect = true,
            ShowNodeToolTips = true,
            StateImageList = _checkImages,
            ImageList = _icons.Images,
            Font = Font,
        };
        t.BeforeExpand += (_, e) => { if (e.Node != null) PopulateNode(e.Node); };
        t.AfterSelect += (_, e) =>
        {
            if (e.Node?.Tag is not UiTreeTag tag) return;
            _curNode = tag.Item;
            RefreshRows(false);
        };
        t.MouseDown += OnTreeMouseDown;
        t.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Space && _tree.SelectedNode?.Tag is UiTreeTag tg)
            {
                ToggleItem(tg.Item, null);
                e.Handled = e.SuppressKeyPress = true;
            }
        };
        t.ContextMenuStrip = MakeContext(() =>
            _tree.SelectedNode?.Tag is UiTreeTag tg ? new List<RecoveredItem> { tg.Item } : new List<RecoveredItem>());
        return t;
    }

    private Font BoldFont => _boldFont ??= new Font(Font, FontStyle.Bold);

    private static string NodeText(RecoveredItem it) => it.IsDeleted && it.Source != FileSource.Virtual ? it.Name + " (deleted)" : it.Name;

    private TreeNode? AddFolderNode(TreeNodeCollection nodes, RecoveredItem it)
    {
        if (_nodes.ContainsKey(it.Id)) return null;
        int icon = _icons.FolderIndex;
        var n = new TreeNode(NodeText(it))
        {
            Tag = new UiTreeTag(it),
            ImageIndex = icon,
            SelectedImageIndex = icon,
            StateImageIndex = UiCheckImages.Unchecked,
            ToolTipText = it.Name,
        };
        if (it.IsDeleted && it.Source != FileSource.Virtual) n.ForeColor = Color.DarkRed;
        if (it.ParentId < 0) n.NodeFont = BoldFont;
        if (_model.HasSubFolders(it.Id)) n.Nodes.Add(new TreeNode("…"));
        _nodes[it.Id] = n;
        nodes.Add(n);
        return n;
    }

    private void PopulateNode(TreeNode node)
    {
        if (node.Tag is not UiTreeTag tag || tag.Populated) return;
        _tree.BeginUpdate();
        try
        {
            node.Nodes.Clear();
            var dirs = new List<RecoveredItem>();
            foreach (var c in _model.ChildrenOf(tag.Item.Id)) if (c.IsDirectory) dirs.Add(c);
            dirs.Sort((a, b) => UiNaturalComparer.Instance.Compare(a.Name, b.Name));
            foreach (var d in dirs) AddFolderNode(node.Nodes, d);
            tag.Populated = true;
        }
        finally { _tree.EndUpdate(); }
        _treeStatesDirty = true;
    }

    private void UpdateTreeForNew(List<RecoveredItem> items)
    {
        bool began = false;
        foreach (var it in items)
        {
            if (!it.IsDirectory || _nodes.ContainsKey(it.Id)) continue;
            if (!began) { _tree.BeginUpdate(); began = true; }
            if (it.ParentId < 0 || it.ParentId == it.Id) AddFolderNode(_tree.Nodes, it);
            else if (_nodes.TryGetValue(it.ParentId, out var pn) && pn.Tag is UiTreeTag tag)
            {
                if (tag.Populated) AddFolderNode(pn.Nodes, it);
                else if (pn.Nodes.Count == 0) pn.Nodes.Add(new TreeNode("…"));
            }
        }
        if (began) _tree.EndUpdate();
    }

    // ------------------------------------------------------------------ draining the session

    private void IngestTick()
    {
        if (_buildRunning > 0) return;      // a background filter reads the model: keep it stable
        var s = _session;
        _drainBuf.Clear();
        int n = s.DrainNew(_drainBuf, 50_000);
        if (n == 0)
        {
            if (_needAdopt && !AnyOperationRunning)
            {
                _needAdopt = false;
                _model.RecomputeChecked();   // sizes may have been trimmed after items were checked
                var adopted = _model.AdoptOrphans();
                if (adopted.Count > 0)
                {
                    UpdateTreeForNew(adopted);
                    _rowsDirty = true;
                    _treeStatesDirty = true;
                    Log($"{adopted.Count:N0} items had no parent folder and were placed at the top level.");
                }
            }
            return;
        }
        _touched.Clear();
        _model.Ingest(_drainBuf, _touched);
        UpdateTreeForNew(_drainBuf);
        long selKey = _curNode?.Id ?? -1;
        if (_filter.Active)
        {
            foreach (var it in _drainBuf) if (!it.IsDirectory) { _rowsDirty = true; break; }
        }
        else if (_touched.Contains(selKey)) _rowsDirty = true;
        _treeStatesDirty = true;
    }

    private void MaybeRefreshTreeStates()
    {
        if (!_treeStatesDirty) return;
        long gap = _model.All.Count > 100_000 ? 2500 : 700;
        if (Environment.TickCount64 - _lastTreeStates < gap) return;
        RefreshTreeStates();
    }

    private void RefreshTreeStates()
    {
        _treeStatesDirty = false;
        _lastTreeStates = Environment.TickCount64;
        var stack = new Stack<TreeNode>();
        foreach (TreeNode n in _tree.Nodes) stack.Push(n);
        _tree.BeginUpdate();
        try
        {
            while (stack.Count > 0)
            {
                var n = stack.Pop();
                if (n.Tag is not UiTreeTag t) continue;
                int st = _model.GetFolderState(t.Item);
                if (n.StateImageIndex != st) n.StateImageIndex = st;
                if (n.IsExpanded) foreach (TreeNode c in n.Nodes) stack.Push(c);
            }
        }
        finally { _tree.EndUpdate(); }
    }

    // ------------------------------------------------------------------ check boxes

    private int DisplayState(RecoveredItem it) => it.IsDirectory ? _model.GetFolderState(it) : (it.Checked ? 1 : 0);

    private void OnTreeMouseDown(object? sender, MouseEventArgs e)
    {
        var hit = _tree.HitTest(e.Location);
        if (hit.Node == null) return;
        if (e.Button == MouseButtons.Right) { _tree.SelectedNode = hit.Node; return; }
        if (e.Button == MouseButtons.Left && hit.Location == TreeViewHitTestLocations.StateImage && hit.Node.Tag is UiTreeTag t)
            ToggleItem(t.Item, null);
    }

    /// <summary>Toggles one row/node (none/mixed -> checked, all -> unchecked); applies to the whole group if given.</summary>
    private void ToggleItem(RecoveredItem clicked, IReadOnlyList<RecoveredItem>? group)
    {
        bool v = DisplayState(clicked) != 1;
        ApplyCheck(group ?? new[] { clicked }, v);
    }

    private void ApplyCheck(IEnumerable<RecoveredItem> items, bool v)
    {
        foreach (var it in items) _model.SetCheckedTree(it, v);
        AfterCheckChanged();
    }

    private void AfterCheckChanged()
    {
        _model.InvalidateStates();
        RefreshTreeStates();
        _list.Invalidate();
    }

    // ------------------------------------------------------------------ navigation

    private void RevealInTree(RecoveredItem item, bool selectInList)
    {
        var chain = _session.GetChain(item);
        TreeNode? target = null;
        foreach (var c in chain)
        {
            if (!c.IsDirectory || !_nodes.TryGetValue(c.Id, out var n)) break;
            target = n;
            if (!ReferenceEquals(c, item)) n.Expand();
        }
        if (target == null) return;
        if (selectInList && !item.IsDirectory)
        {
            _pendingSelectId = item.Id;
            if (_filter.Active) ClearFilters();
        }
        target.EnsureVisible();
        if (ReferenceEquals(_tree.SelectedNode, target) && ReferenceEquals(_curNode, (target.Tag as UiTreeTag)?.Item)) RefreshRows(false);
        else _tree.SelectedNode = target;
        _tree.Focus();
    }

    private void ResetResultsUi()
    {
        _buildGen++;
        _buildCts?.Cancel();
        _model = new UiResultsModel();       // a running background build keeps the old model
        _tree.BeginUpdate();
        _tree.Nodes.Clear();
        _tree.EndUpdate();
        _nodes.Clear();
        _curNode = null;
        _rows = new List<RecoveredItem>();
        _list.VirtualListSize = 0;
        _list.Invalidate();
        _fCount.Text = "Showing 0 items";
        _rowsDirty = false;
        _treeStatesDirty = false;
        _needAdopt = false;
        _pendingSelectId = null;
        _drainBuf.Clear();
        try { _preview.Clear(); } catch (ObjectDisposedException) { }
    }
}
