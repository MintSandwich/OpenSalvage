// Shared result store for one source device. Thread-safe. Do NOT change without updating docs/SPEC.md.
namespace OpenSalvage.Core;

public sealed class ScanSession : IScanSink
{
    private readonly object _lock = new();
    private readonly List<RecoveredItem> _items = new();
    private readonly Dictionary<long, RecoveredItem> _byId = new();
    private readonly Queue<RecoveredItem> _undrained = new();
    private long _nextId;
    private int _itemCount, _fileCount, _folderCount, _deletedCount, _carvedCount;
    private long _fileBytes;

    // ---- Source description ----
    public string SourcePath = "";
    public string SourceDescription = "";
    public long SourceLength;
    public int SectorSize = 512;

    // ---- Scan state (persisted by SessionStore). Lock the collection object itself when touching it from another thread. ----
    public readonly List<PartitionInfo> Partitions = new();
    public bool QuickScanDone;
    public bool DeepScanDone;
    public long DeepScanNextOffset = -1;  // >= 0: an interrupted deep scan can continue from here
    public long DeepScanRangeStart;
    public long DeepScanRangeEnd = -1;
    public readonly HashSet<long> ScannedVolumeOffsets = new(); // partition offsets whose file system was already enumerated
    public readonly List<PendingMftRecord> PendingMftRecords = new();
    public long DeepScannedBytes;
    public long ZeroBytes;

    // ---- Counters (safe to read from any thread) ----
    public int ItemCount => Volatile.Read(ref _itemCount);
    public int FileCount => Volatile.Read(ref _fileCount);
    public int FolderCount => Volatile.Read(ref _folderCount);
    public int DeletedCount => Volatile.Read(ref _deletedCount);
    public int CarvedCount => Volatile.Read(ref _carvedCount);
    public long FileBytes => Interlocked.Read(ref _fileBytes);

    public long NewId() => Interlocked.Increment(ref _nextId);
    public long LastId => Interlocked.Read(ref _nextId);

    public void EnsureNextIdAtLeast(long id)
    {
        long cur;
        while ((cur = Interlocked.Read(ref _nextId)) < id && Interlocked.CompareExchange(ref _nextId, id, cur) != cur) { }
    }

    /// <summary>Adds an item (thread-safe). Items may arrive before their parent folder.</summary>
    public void Add(RecoveredItem item)
    {
        if (item.IsDirectory) item.Category = FileCategory.Folder;
        else if (item.Category == FileCategory.Unknown) item.Category = FileTypes.FromName(item.Name);
        lock (_lock)
        {
            if (!_byId.TryAdd(item.Id, item)) throw new InvalidOperationException($"Duplicate item id {item.Id} ({item.Name})");
            _items.Add(item);
            _undrained.Enqueue(item);
            _itemCount++;
            if (item.IsDirectory) _folderCount++;
            else
            {
                _fileCount++;
                _fileBytes += item.Size;
                if (item.IsDeleted) _deletedCount++;
                if (item.Source == FileSource.Carved) _carvedCount++;
            }
        }
        EnsureNextIdAtLeast(item.Id);
    }

    /// <summary>Moves up to max items added since the last call into target (for the UI). Returns the count moved.</summary>
    public int DrainNew(List<RecoveredItem> target, int max = int.MaxValue)
    {
        lock (_lock)
        {
            int n = Math.Min(max, _undrained.Count);
            for (int i = 0; i < n; i++) target.Add(_undrained.Dequeue());
            return n;
        }
    }

    public RecoveredItem? Get(long id)
    {
        lock (_lock) return _byId.TryGetValue(id, out var it) ? it : null;
    }

    /// <summary>Copy of all items in insertion order.</summary>
    public List<RecoveredItem> Snapshot()
    {
        lock (_lock) return new List<RecoveredItem>(_items);
    }

    /// <summary>Ancestors from the top-level root down to (and including) item. Cycle-safe.</summary>
    public List<RecoveredItem> GetChain(RecoveredItem item)
    {
        var chain = new List<RecoveredItem>();
        lock (_lock)
        {
            var cur = item;
            var seen = new HashSet<long>();
            while (seen.Add(cur.Id) && chain.Count < 1024)
            {
                chain.Add(cur);
                if (cur.ParentId < 0 || !_byId.TryGetValue(cur.ParentId, out var parent)) break;
                cur = parent;
            }
        }
        chain.Reverse();
        return chain;
    }

    public string GetPath(RecoveredItem item, string separator = "\\")
    {
        var chain = GetChain(item);
        var names = new string[chain.Count];
        for (int i = 0; i < chain.Count; i++) names[i] = chain[i].Name;
        return string.Join(separator, names);
    }

    /// <summary>Call after changing the Size of an already-added file (e.g. carved file trimmed).</summary>
    public void AdjustFileBytes(long delta) => Interlocked.Add(ref _fileBytes, delta);
}
