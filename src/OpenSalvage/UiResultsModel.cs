using OpenSalvage.Core;

namespace OpenSalvage;

/// <summary>Display text helpers shared by the list, filter and tree.</summary>
internal static class UiText
{
    public static string StatusOf(RecoveredItem it) =>
        it.Source == FileSource.Virtual ? "" :
        it.Source == FileSource.Carved ? "Carved" :
        it.Source == FileSource.NtfsOrphan ? "Lost (old MFT)" :
        it.IsDeleted ? "Deleted" : "Existing";

    public static string QualityOf(Recoverability q) => q switch
    {
        Recoverability.Good => "Good",
        Recoverability.Partial => "Partial",
        Recoverability.Poor => "Poor",
        Recoverability.Overwritten => "Overwritten",
        Recoverability.Zeroed => "Zeroed (empty)",
        Recoverability.NoData => "No data",
        _ => "",
    };

    public static string SourceOf(FileSource s) => s switch
    {
        FileSource.Ntfs => "NTFS",
        FileSource.Fat => "FAT",
        FileSource.ExFat => "exFAT",
        FileSource.NtfsOrphan => "NTFS (old MFT)",
        FileSource.Carved => "Carved",
        _ => "",
    };

    public static string TypeOf(RecoveredItem it)
    {
        if (it.IsDirectory) return it.Source == FileSource.Virtual ? "Source" : "File folder";
        string e = it.Extension;
        return e.Length == 0 ? "File" : e.ToUpperInvariant() + " file";
    }

    public static string DateOf(long utcTicks)
    {
        if (utcTicks <= 0 || utcTicks > DateTime.MaxValue.Ticks) return "";
        try { return new DateTime(utcTicks, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm"); }
        catch (ArgumentException) { return ""; }
    }

    /// <summary>Case-insensitive glob match (* and ?) over the whole text.</summary>
    public static bool WildcardMatch(string pattern, string text)
    {
        int p = 0, t = 0, star = -1, mark = 0;
        while (t < text.Length)
        {
            if (p < pattern.Length && pattern[p] != '*' &&
                (pattern[p] == '?' || char.ToUpperInvariant(pattern[p]) == char.ToUpperInvariant(text[t]))) { p++; t++; }
            else if (p < pattern.Length && pattern[p] == '*') { star = p++; mark = t; }
            else if (star >= 0) { p = star + 1; t = ++mark; }
            else return false;
        }
        while (p < pattern.Length && pattern[p] == '*') p++;
        return p == pattern.Length;
    }
}

/// <summary>Natural (digit-aware, case-insensitive) string order.</summary>
internal sealed class UiNaturalComparer : IComparer<string>
{
    public static readonly UiNaturalComparer Instance = new();

    public int Compare(string? a, string? b)
    {
        if (ReferenceEquals(a, b)) return 0;
        if (a == null) return -1;
        if (b == null) return 1;
        int i = 0, j = 0;
        while (i < a.Length && j < b.Length)
        {
            char ca = a[i], cb = b[j];
            if (char.IsAsciiDigit(ca) && char.IsAsciiDigit(cb))
            {
                int si = i, sj = j;
                while (si < a.Length && a[si] == '0') si++;
                while (sj < b.Length && b[sj] == '0') sj++;
                int ei = si, ej = sj;
                while (ei < a.Length && char.IsAsciiDigit(a[ei])) ei++;
                while (ej < b.Length && char.IsAsciiDigit(b[ej])) ej++;
                int li = ei - si, lj = ej - sj;
                if (li != lj) return li < lj ? -1 : 1;
                int c = string.CompareOrdinal(a, si, b, sj, li);
                if (c != 0) return c < 0 ? -1 : 1;
                i = ei; j = ej;
                continue;
            }
            char ua = char.ToUpperInvariant(ca), ub = char.ToUpperInvariant(cb);
            if (ua != ub) return ua < ub ? -1 : 1;
            i++; j++;
        }
        int ra = a.Length - i, rb = b.Length - j;
        return ra == rb ? 0 : ra < rb ? -1 : 1;
    }
}

/// <summary>Immutable snapshot of the filter bar.</summary>
internal sealed class UiFilter
{
    public static readonly UiFilter None = new();

    public string Text = "";
    public FileCategory? Category;
    public int Status;        // 0 all, 1 deleted, 2 existing, 3 carved, 4 lost
    public long MinSize = -1, MaxSize = -1;
    public long FromTicks, ToTicks;   // modified range (UTC ticks), ToTicks exclusive; 0 = unset
    public int Quality;       // 0 any, 1 good only, 2 hide overwritten/zeroed/no data

    public bool Active => Text.Length > 0 || Category != null || Status != 0 || MinSize >= 0 || MaxSize >= 0 ||
                          FromTicks > 0 || ToTicks > 0 || Quality != 0;

    private static readonly char[] WildChars = { (char)42, (char)63 };
    private bool Wild => Text.IndexOfAny(WildChars) >= 0;

    public bool Matches(RecoveredItem it)
    {
        if (Text.Length > 0)
        {
            if (Wild ? !UiText.WildcardMatch(Text, it.Name) : it.Name.IndexOf(Text, StringComparison.OrdinalIgnoreCase) < 0) return false;
        }
        if (Category is FileCategory c && it.Category != c && !(c == FileCategory.Other && it.Category == FileCategory.Unknown)) return false;
        switch (Status)
        {
            case 1: if (!it.IsDeleted || it.Source == FileSource.Carved || it.Source == FileSource.NtfsOrphan) return false; break;
            case 2: if (it.IsDeleted) return false; break;
            case 3: if (it.Source != FileSource.Carved) return false; break;
            case 4: if (it.Source != FileSource.NtfsOrphan) return false; break;
        }
        if (MinSize >= 0 && it.Size < MinSize) return false;
        if (MaxSize >= 0 && it.Size > MaxSize) return false;
        if (FromTicks > 0 || ToTicks > 0)
        {
            long m = it.ModifiedUtcTicks;
            if (m <= 0) return false;
            if (FromTicks > 0 && m < FromTicks) return false;
            if (ToTicks > 0 && m >= ToTicks) return false;
        }
        if (Quality == 1 && it.Quality != Recoverability.Good) return false;
        if (Quality == 2 && it.Quality is Recoverability.Overwritten or Recoverability.Zeroed or Recoverability.NoData) return false;
        return true;
    }
}

/// <summary>
/// In-memory result tree built from drained ScanSession items. UI-thread only, except BuildRows which may run on a
/// worker while the owner pauses ingestion.
/// </summary>
internal sealed class UiResultsModel
{
    private const int FolderStateScanCap = 400_000;

    public readonly Dictionary<long, RecoveredItem> ById = new();
    public readonly Dictionary<long, List<RecoveredItem>> Children = new();
    public readonly List<RecoveredItem> Roots = new();
    public readonly List<RecoveredItem> All = new();
    private readonly HashSet<long> _hasSubFolders = new();
    private readonly Dictionary<long, byte> _stateCache = new();
    private static readonly List<RecoveredItem> Empty = new();

    public long CheckedCount { get; private set; }
    public long CheckedBytes { get; private set; }

    public void Reset()
    {
        ById.Clear(); Children.Clear(); Roots.Clear(); All.Clear(); _hasSubFolders.Clear(); _stateCache.Clear();
        CheckedCount = 0; CheckedBytes = 0;
    }

    public bool HasSubFolders(long id) => _hasSubFolders.Contains(id);

    public List<RecoveredItem> ChildrenOf(long id) => Children.TryGetValue(id, out var l) ? l : Empty;

    /// <summary>Adds drained items. touchedParents receives every ParentId that got a new child (-1 for roots).</summary>
    public void Ingest(List<RecoveredItem> items, HashSet<long> touchedParents)
    {
        foreach (var it in items)
        {
            if (!ById.TryAdd(it.Id, it)) continue;
            All.Add(it);
            if (it.ParentId < 0 || it.ParentId == it.Id) { Roots.Add(it); touchedParents.Add(-1); }
            else
            {
                if (!Children.TryGetValue(it.ParentId, out var l)) Children[it.ParentId] = l = new List<RecoveredItem>();
                l.Add(it);
                touchedParents.Add(it.ParentId);
                if (it.IsDirectory) _hasSubFolders.Add(it.ParentId);
            }
            if (it.Checked && !it.IsDirectory) { CheckedCount++; CheckedBytes += it.Size; }
        }
        _stateCache.Clear();
    }

    /// <summary>Moves children whose parent never arrived to the top level. Returns the adopted items.</summary>
    public List<RecoveredItem> AdoptOrphans()
    {
        var adopted = new List<RecoveredItem>();
        List<long>? lost = null;
        foreach (var key in Children.Keys)
            if (!ById.ContainsKey(key)) (lost ??= new List<long>()).Add(key);
        if (lost == null) return adopted;
        foreach (long key in lost)
        {
            var l = Children[key];
            Children.Remove(key);
            _hasSubFolders.Remove(key);
            foreach (var it in l) { it.ParentId = -1; Roots.Add(it); adopted.Add(it); }
        }
        return adopted;
    }

    // ---------------- check state ----------------

    public void InvalidateStates() => _stateCache.Clear();

    public void SetChecked(RecoveredItem it, bool v)
    {
        if (it.Checked == v) return;
        it.Checked = v;
        if (!it.IsDirectory)
        {
            if (v) { CheckedCount++; CheckedBytes += it.Size; } else { CheckedCount--; CheckedBytes -= it.Size; }
        }
    }

    /// <summary>Sets it and every descendant (iterative walk, cycle-safe).</summary>
    public void SetCheckedTree(RecoveredItem it, bool v)
    {
        SetChecked(it, v);
        if (!it.IsDirectory) { _stateCache.Clear(); return; }
        foreach (var d in Descendants(it)) SetChecked(d, v);
        _stateCache.Clear();
    }

    public void UncheckAll()
    {
        foreach (var it in All) it.Checked = false;
        CheckedCount = 0; CheckedBytes = 0;
        _stateCache.Clear();
    }

    public void RecomputeChecked()
    {
        long n = 0, b = 0;
        foreach (var it in All) if (it.Checked && !it.IsDirectory) { n++; b += it.Size; }
        CheckedCount = n; CheckedBytes = b;
        _stateCache.Clear();
    }

    public int CheckByExtension(string ext, bool v)
    {
        int n = 0;
        foreach (var it in All)
            if (!it.IsDirectory && string.Equals(it.Extension, ext, StringComparison.Ordinal)) { SetChecked(it, v); n++; }
        _stateCache.Clear();
        return n;
    }

    /// <summary>0 = none checked, 1 = all checked, 2 = mixed. Computed from descendant files (early exit on mixed).</summary>
    public int GetFolderState(RecoveredItem folder)
    {
        if (CheckedCount == 0) return 0;
        if (_stateCache.TryGetValue(folder.Id, out byte cached)) return cached;
        bool anyChecked = false, anyUnchecked = false, sawFile = false;
        int visited = 0;
        var stack = new Stack<long>();
        stack.Push(folder.Id);
        var seenFolders = new HashSet<long> { folder.Id };
        while (stack.Count > 0 && !(anyChecked && anyUnchecked) && visited < FolderStateScanCap)
        {
            if (!Children.TryGetValue(stack.Pop(), out var list)) continue;
            foreach (var c in list)
            {
                if (++visited > FolderStateScanCap) break;
                if (c.IsDirectory) { if (seenFolders.Add(c.Id)) stack.Push(c.Id); }
                else
                {
                    sawFile = true;
                    if (c.Checked) anyChecked = true; else anyUnchecked = true;
                    if (anyChecked && anyUnchecked) break;
                }
            }
        }
        int r = !sawFile ? (folder.Checked ? 1 : 0) : (anyChecked && anyUnchecked) ? 2 : anyChecked ? 1 : 0;
        _stateCache[folder.Id] = (byte)r;
        return r;
    }

    /// <summary>All descendants (files and folders) of root, not including root. Iterative and cycle-safe.</summary>
    public IEnumerable<RecoveredItem> Descendants(RecoveredItem root)
    {
        var stack = new Stack<long>();
        var seen = new HashSet<long> { root.Id };
        stack.Push(root.Id);
        while (stack.Count > 0)
        {
            if (!Children.TryGetValue(stack.Pop(), out var list)) continue;
            for (int i = 0; i < list.Count; i++)
            {
                var c = list[i];
                if (!seen.Add(c.Id)) continue;
                yield return c;
                if (c.IsDirectory) stack.Push(c.Id);
            }
        }
    }

    /// <summary>Expands folders to all their descendant files; plain files pass through. Duplicates removed.</summary>
    public List<RecoveredItem> CollectFiles(IEnumerable<RecoveredItem> items)
    {
        var result = new List<RecoveredItem>();
        var seen = new HashSet<long>();
        foreach (var it in items)
        {
            if (!it.IsDirectory) { if (seen.Add(it.Id)) result.Add(it); continue; }
            foreach (var d in Descendants(it))
                if (!d.IsDirectory && seen.Add(d.Id)) result.Add(d);
        }
        return result;
    }

    // ---------------- rows ----------------

    public List<RecoveredItem> BuildRows(RecoveredItem? node, UiFilter filter, int col, bool asc,
                                         Func<RecoveredItem, string> pathOf, CancellationToken ct)
    {
        var result = new List<RecoveredItem>();
        if (!filter.Active)
        {
            var src = node == null ? Roots : ChildrenOf(node.Id);
            var folders = new List<RecoveredItem>();
            var files = new List<RecoveredItem>();
            foreach (var it in src) (it.IsDirectory ? folders : files).Add(it);
            ct.ThrowIfCancellationRequested();
            SortList(folders, col, asc, pathOf, ct);
            SortList(files, col, asc, pathOf, ct);
            result.AddRange(folders);
            result.AddRange(files);
            return result;
        }

        int n = 0;
        if (node == null)
        {
            foreach (var it in All)
            {
                if ((++n & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
                if (!it.IsDirectory && filter.Matches(it)) result.Add(it);
            }
        }
        else
        {
            foreach (var it in Descendants(node))
            {
                if ((++n & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
                if (!it.IsDirectory && filter.Matches(it)) result.Add(it);
            }
        }
        SortList(result, col, asc, pathOf, ct);
        return result;
    }

    private static void SortList(List<RecoveredItem> list, int col, bool asc, Func<RecoveredItem, string> pathOf, CancellationToken ct)
    {
        if (list.Count < 2) return;
        ct.ThrowIfCancellationRequested();
        if (col == 8)
        {
            var arr = list.ToArray();
            var keys = new string[arr.Length];
            for (int i = 0; i < arr.Length; i++)
            {
                if ((i & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
                keys[i] = pathOf(arr[i]);
            }
            Array.Sort(keys, arr, StringComparer.OrdinalIgnoreCase);
            if (!asc) Array.Reverse(arr);
            list.Clear();
            list.AddRange(arr);
            return;
        }
        Comparison<RecoveredItem> cmp = col switch
        {
            0 => (a, b) => UiNaturalComparer.Instance.Compare(a.Name, b.Name),
            1 => (a, b) => a.Size.CompareTo(b.Size),
            2 => (a, b) =>
            {
                int c = string.CompareOrdinal(a.Extension, b.Extension);
                return c != 0 ? c : UiNaturalComparer.Instance.Compare(a.Name, b.Name);
            },
            3 => (a, b) => a.ModifiedUtcTicks.CompareTo(b.ModifiedUtcTicks),
            4 => (a, b) => a.CreatedUtcTicks.CompareTo(b.CreatedUtcTicks),
            5 => (a, b) => string.CompareOrdinal(UiText.StatusOf(a), UiText.StatusOf(b)),
            6 => (a, b) => ((int)a.Quality).CompareTo((int)b.Quality),
            7 => (a, b) => ((int)a.Source).CompareTo((int)b.Source),
            9 => (a, b) => a.FirstDataOffset.CompareTo(b.FirstDataOffset),
            _ => (a, b) => UiNaturalComparer.Instance.Compare(a.Name, b.Name),
        };
        list.Sort((a, b) =>
        {
            int c = cmp(a, b);
            if (c != 0) return asc ? c : -c;
            return a.Id.CompareTo(b.Id);
        });
    }
}
