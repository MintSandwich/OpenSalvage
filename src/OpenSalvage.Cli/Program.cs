using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using OpenSalvage.Core;
using OpenSalvage.Core.Imaging;
using OpenSalvage.Core.IO;
using OpenSalvage.Core.Partitions;
using OpenSalvage.Core.Recovery;
using OpenSalvage.Core.Scanning;

namespace OpenSalvage.Cli;

public static class Program
{
    private const string Usage = """
        OpenSalvageCli - free, unlimited data recovery (the source is only ever read; only restore-table / undo-table write to it)

        Usage:
          OpenSalvageCli list
          OpenSalvageCli scan    <source> [--deep] [--no-carve] [--range <start>-<end>] [--csv <file>] [--save <session>]
          OpenSalvageCli recover <source> --out <dir> [--deep] [--no-carve] [--deleted-only] [--include <glob;glob>]
                                 [--types jpg,png] [--flat] [--load <session>] [--skip-zero]
          OpenSalvageCli image   <source> <dest.img> [--resume]
          OpenSalvageCli partitions <source>   (partition table, unallocated space, lost partitions)
          OpenSalvageCli restore-table <source> --backup <file> [--load <session>] [--gpt|--mbr] [--select 1,2]
                                 [--type 1=efi,2=basic] [--yes] [--force]
                                 (write a new partition table for lost partitions; without --yes only shows the plan)
          OpenSalvageCli undo-table <source> --backup <file> [--yes] [--force]
                                 (put the original sectors back from the backup file)

        <source> is an image file path, \\.\PhysicalDriveN or \\.\X:
        Recovered files are copied to --out, which must be on a different drive than the source.
        restore-table / undo-table only accept a physical disk (\\.\PhysicalDriveN) or an image file, never a drive letter.
        Exit codes: 0 success, 1 error, 2 bad arguments or refused.
        """;

    private sealed class ArgException : Exception { public ArgException(string m) : base(m) { } }

    private sealed class ParsedArgs
    {
        public readonly List<string> Positional = new();
        public readonly HashSet<string> Flags = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, string> Values = new(StringComparer.OrdinalIgnoreCase);
        public bool Has(string f) => Flags.Contains(f);
        public string? Get(string k) => Values.TryGetValue(k, out var v) ? v : null;
    }

    private static readonly OperationControl Ctl = new();
    private static int _ctrlC;
    private static volatile bool _writing;   // true while the partition table is being written: Ctrl+C / Ctrl+Break must not kill the process

    public static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (args.Length == 0 || args[0] is "-h" or "--help" or "/?" or "help")
        {
            (args.Length == 0 ? Console.Error : Console.Out).WriteLine(Usage);
            return args.Length == 0 ? 2 : 0;
        }

        Console.CancelKeyPress += (_, e) =>
        {
            if (_writing)
            {
                e.Cancel = true;
                Console.Error.WriteLine();
                Console.Error.WriteLine("Writing the partition table; please wait, do not close this window.");
                return;
            }
            if (Interlocked.Increment(ref _ctrlC) == 1)
            {
                e.Cancel = true;
                Console.Error.WriteLine();
                Console.Error.WriteLine("Cancelling... (press Ctrl+C again to exit immediately)");
                Ctl.Cancel();
            }
            else e.Cancel = false;
        };

        try
        {
            string cmd = args[0].ToLowerInvariant();
            var rest = args.AsSpan(1).ToArray();
            switch (cmd)
            {
                case "list": return CmdList(Parse(rest, Array.Empty<string>(), Array.Empty<string>(), 0, 0));
                case "scan":
                    return CmdScan(Parse(rest, new[] { "--deep", "--no-carve" }, new[] { "--range", "--csv", "--save" }, 1, 1));
                case "recover":
                    return CmdRecover(Parse(rest, new[] { "--deep", "--no-carve", "--deleted-only", "--flat", "--skip-zero" },
                        new[] { "--out", "--include", "--types", "--load" }, 1, 1));
                case "partitions": return CmdPartitions(Parse(rest, Array.Empty<string>(), Array.Empty<string>(), 1, 1));
                case "image": return CmdImage(Parse(rest, new[] { "--resume" }, Array.Empty<string>(), 2, 2));
                case "restore-table":
                    return CmdRestoreTable(Parse(rest, new[] { "--gpt", "--mbr", "--yes", "--force" }, new[] { "--backup", "--load", "--select", "--type" }, 1, 1));
                case "undo-table":
                    return CmdUndoTable(Parse(rest, new[] { "--yes", "--force" }, new[] { "--backup" }, 1, 1));
                default: throw new ArgException($"unknown command '{args[0]}'");
            }
        }
        catch (ArgException ex)
        {
            Console.Error.WriteLine("error: " + ex.Message);
            Console.Error.WriteLine();
            Console.Error.WriteLine(Usage);
            return 2;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("Cancelled.");
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("error: " + ex.Message);
            return 1;
        }
    }

    // ------------------------------------------------------------------ argument parsing

    private static ParsedArgs Parse(string[] a, string[] flags, string[] valued, int minPos, int maxPos)
    {
        var p = new ParsedArgs();
        for (int i = 0; i < a.Length; i++)
        {
            string s = a[i];
            if (s.StartsWith("--", StringComparison.Ordinal))
            {
                string name = s, val = "";
                bool hasInline = false;
                int eq = s.IndexOf('=');
                if (eq > 0) { name = s[..eq]; val = s[(eq + 1)..]; hasInline = true; }
                if (Array.Exists(flags, f => f.Equals(name, StringComparison.OrdinalIgnoreCase)))
                {
                    if (hasInline) throw new ArgException($"option {name} does not take a value");
                    p.Flags.Add(name);
                }
                else if (Array.Exists(valued, f => f.Equals(name, StringComparison.OrdinalIgnoreCase)))
                {
                    if (!hasInline)
                    {
                        if (i + 1 >= a.Length) throw new ArgException($"option {name} needs a value");
                        val = a[++i];
                    }
                    p.Values[name] = val;
                }
                else throw new ArgException($"unknown option {s}");
            }
            else p.Positional.Add(s);
        }
        if (p.Positional.Count < minPos) throw new ArgException("missing argument(s)");
        if (p.Positional.Count > maxPos) throw new ArgException($"unexpected argument '{p.Positional[maxPos]}'");
        return p;
    }

    // ------------------------------------------------------------------ progress reporting

    private sealed class Reporter : IDisposable
    {
        private readonly OperationStatus _st;
        private readonly Thread _t;
        private volatile bool _stop;
        private int _lastLen;
        private readonly bool _redirected = Console.IsErrorRedirected;

        public Reporter(OperationStatus st)
        {
            _st = st;
            _t = new Thread(Loop) { IsBackground = true, Name = "progress" };
            _t.Start();
        }

        private void Loop()
        {
            var sw = Stopwatch.StartNew();
            long lastDone = 0; double lastT = 0; string lastPhase = "";
            double rate = 0;
            while (!_stop)
            {
                Thread.Sleep(500);
                if (_stop) break;
                try
                {
                    DrainLog();
                    string phase = _st.Phase;
                    long done = Interlocked.Read(ref _st.Done), total = Interlocked.Read(ref _st.Total);
                    double now = sw.Elapsed.TotalSeconds;
                    if (phase != lastPhase) { lastPhase = phase; lastDone = done; lastT = now; rate = 0; }
                    else if (now - lastT >= 0.4)
                    {
                        double inst = (done - lastDone) / (now - lastT);
                        rate = rate <= 0 ? inst : rate * 0.6 + inst * 0.4;
                        lastDone = done; lastT = now;
                    }
                    var sb = new StringBuilder();
                    sb.Append(phase.Length == 0 ? "working" : phase);
                    if (total > 0) sb.Append($" {Math.Min(100.0, done * 100.0 / total):0.0}%");
                    if (_st.Unit == "bytes") { if (rate > 0) sb.Append(' ').Append(Fmt.Rate(rate)); }
                    else if (rate > 0) sb.Append($" {rate:0.#} {_st.Unit}/s");
                    if (total > 0 && rate > 0 && done < total) sb.Append(" ETA ").Append(Fmt.Duration(TimeSpan.FromSeconds((total - done) / rate)));
                    string d = _st.Detail;
                    if (d.Length > 0) sb.Append("  ").Append(d.Length > 40 ? "..." + d[^37..] : d);
                    Show(sb.ToString());
                }
                catch (Exception) { /* progress display must never break the operation */ }
            }
        }

        private void Show(string line)
        {
            if (_redirected) { Console.Error.WriteLine(line); return; }
            int w;
            try { w = Math.Max(20, Console.WindowWidth - 1); } catch { w = 100; }
            if (line.Length > w) line = line[..w];
            string pad = _lastLen > line.Length ? new string(' ', _lastLen - line.Length) : "";
            Console.Error.Write("\r" + line + pad);
            _lastLen = line.Length;
        }

        private void Clear()
        {
            if (_redirected || _lastLen == 0) return;
            Console.Error.Write("\r" + new string(' ', _lastLen) + "\r");
            _lastLen = 0;
        }

        public void DrainLog()
        {
            bool cleared = false;
            while (_st.Log.TryDequeue(out var line))
            {
                if (!cleared) { Clear(); cleared = true; }
                Console.Error.WriteLine(line);
            }
        }

        public void Dispose()
        {
            _stop = true;
            _t.Join(2000);
            DrainLog();
            Clear();
        }
    }

    private static void Run(OperationStatus status, Action work)
    {
        using var rep = new Reporter(status);
        work();
    }

    // ------------------------------------------------------------------ commands

    private static int CmdList(ParsedArgs a)
    {
        if (!DeviceEnumerator.IsElevated())
            Console.Error.WriteLine("note: not running as Administrator - physical disks and volumes may be missing or unreadable.");
        Console.WriteLine("Physical disks:");
        PrintDevices(DeviceEnumerator.GetPhysicalDisks());
        Console.WriteLine();
        Console.WriteLine("Volumes:");
        PrintDevices(DeviceEnumerator.GetVolumes());
        return 0;
    }

    private static void PrintDevices(List<DeviceInfo> devs)
    {
        if (devs.Count == 0) { Console.WriteLine("  (none found)"); return; }
        foreach (var d in devs)
        {
            var extra = new List<string>();
            if (d.IsSystemDisk) extra.Add("system");
            if (d.IsRemovable) extra.Add("removable");
            if (d.PartitionStyle == "RAW") extra.Add("not initialized");
            else if (d.PartitionStyle != null)
            {
                string lay = d.PartitionStyle;
                if (d.PartitionCount >= 0) lay += $", {d.PartitionCount} partition{(d.PartitionCount == 1 ? "" : "s")}";
                if (d.UnallocatedBytes >= 0) lay += $", {Fmt.Size(d.UnallocatedBytes)} unallocated";
                extra.Add(lay);
            }
            Console.WriteLine($"  {d.Path}\t{Fmt.Size(d.Size)}\t{d.DisplayName}{(extra.Count > 0 ? " [" + string.Join(", ", extra) + "]" : "")}");
        }
    }

    private static ScanSession NewSession(IDiskReader disk)
    {
        return new ScanSession
        {
            SourcePath = disk.Path,
            SourceDescription = disk.Path,
            SourceLength = disk.Length,
            SectorSize = disk.SectorSize,
        };
    }

    private static ScanOptions BuildScanOptions(ParsedArgs a)
    {
        var o = new ScanOptions { Carve = !a.Has("--no-carve") };
        string? range = a.Get("--range");
        if (range != null)
        {
            int dash = range.IndexOf('-');
            if (dash < 0) throw new ArgException("--range must look like <start>-<end> (sizes such as 0-500GB)");
            string s = range[..dash].Trim(), e = range[(dash + 1)..].Trim();
            long start = 0, end = -1;
            if (s.Length > 0 && !Fmt.TryParseSize(s, out start)) throw new ArgException($"invalid range start '{s}'");
            if (e.Length > 0 && !Fmt.TryParseSize(e, out end)) throw new ArgException($"invalid range end '{e}'");
            if (end >= 0 && end <= start) throw new ArgException("--range end must be greater than start");
            o.RangeStart = start; o.RangeEnd = end;
        }
        return o;
    }

    private static int CmdScan(ParsedArgs a)
    {
        var opts = BuildScanOptions(a);
        string? csv = a.Get("--csv"), save = a.Get("--save");
        using var disk = DiskReader.Open(a.Positional[0]);
        var session = NewSession(disk);
        var status = new OperationStatus();
        bool cancelled = false;
        try
        {
            Run(status, () =>
            {
                var engine = new ScanEngine(disk, session);
                if (a.Has("--deep")) engine.DeepScan(opts, Ctl, status); else engine.QuickScan(opts, Ctl, status);
            });
        }
        catch (OperationCanceledException) { cancelled = true; }

        PrintSummary(session, disk);

        var files = session.Snapshot().Where(i => !i.IsDirectory).ToList();
        if (!cancelled && files.Count > 0 && (csv != null || files.Count <= 50000))
        {
            try
            {
                Run(status, () => QualityChecker.CheckMany(disk, files, Ctl, status));
            }
            catch (OperationCanceledException) { cancelled = true; }
        }

        if (csv != null)
        {
            CsvExporter.Export(session, files, csv);
            Console.WriteLine($"CSV written: {Path.GetFullPath(csv)} ({files.Count} files)");
        }
        else
        {
            foreach (var f in files)
                Console.WriteLine($"{session.GetPath(f)}\t{f.Size}\t{(f.IsDeleted ? "D" : "E")}\t{f.Source}\t{f.Quality}");
        }
        if (save != null)
        {
            Run(status, () => SessionStore.Save(session, save, status));
            Console.WriteLine($"Session saved: {Path.GetFullPath(save)}");
        }
        if (disk.BadSectorCount > 0) Console.WriteLine($"Unreadable sectors encountered: {disk.BadSectorCount}");
        if (cancelled) { Console.Error.WriteLine("Cancelled - results above are partial."); return 1; }
        return 0;
    }

    private static void PrintSummary(ScanSession session, IDiskReader disk)
    {
        var items = session.Snapshot();
        Console.WriteLine($"Source: {disk.Path} ({Fmt.Size(disk.Length)}, sector {disk.SectorSize})");
        List<PartitionInfo> parts;
        lock (session.Partitions) parts = new List<PartitionInfo>(session.Partitions);
        Console.WriteLine($"Partitions: {parts.Count}");
        for (int pi = 0; pi < parts.Count; pi++)
        {
            int files = 0, deleted = 0;
            foreach (var it in items)
                if (!it.IsDirectory && it.VolumeIndex == pi) { files++; if (it.IsDeleted) deleted++; }
            Console.WriteLine($"  {parts[pi].DisplayName}  -  {files} files, {deleted} deleted");
        }
        var bySource = new SortedDictionary<string, int>();
        int fileCount = 0, deletedCount = 0, carved = 0;
        foreach (var it in items)
        {
            if (it.IsDirectory) continue;
            fileCount++;
            if (it.IsDeleted) deletedCount++;
            if (it.Source == FileSource.Carved) carved++;
            string k = it.Source.ToString();
            bySource[k] = bySource.TryGetValue(k, out var c) ? c + 1 : 1;
        }
        Console.WriteLine($"Total: {fileCount} files ({Fmt.Size(session.FileBytes)}), {session.FolderCount} folders, {deletedCount} deleted, {carved} carved");
        if (bySource.Count > 0)
            Console.WriteLine("By source: " + string.Join(", ", bySource.Select(kv => $"{kv.Key} {kv.Value}")));
    }

    private static IEnumerable<string> SplitList(string s, char sep) =>
        s.Split(sep, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static Regex GlobToRegex(string glob)
    {
        var sb = new StringBuilder("^");
        foreach (char c in glob)
            sb.Append(c switch { '*' => ".*", '?' => ".", _ => Regex.Escape(c.ToString()) });
        sb.Append('$');
        return new Regex(sb.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline);
    }

    private static int CmdRecover(ParsedArgs a)
    {
        string? outDir = a.Get("--out");
        if (string.IsNullOrWhiteSpace(outDir)) throw new ArgException("recover needs --out <dir>");
        var opts = BuildScanOptions(a);

        HashSet<string>? types = null;
        if (a.Get("--types") is string t)
        {
            types = new HashSet<string>(SplitList(t, ',').Select(x => x.TrimStart('.').ToLowerInvariant()), StringComparer.OrdinalIgnoreCase);
            if (types.Count == 0) throw new ArgException("--types is empty");
        }
        List<Regex>? globs = null;
        if (a.Get("--include") is string inc)
        {
            globs = SplitList(inc, ';').Select(GlobToRegex).ToList();
            if (globs.Count == 0) throw new ArgException("--include is empty");
        }

        using var disk = DiskReader.Open(a.Positional[0]);
        var status = new OperationStatus();
        ScanSession session;
        string? load = a.Get("--load");
        bool cancelled = false;
        try
        {
            if (load != null)
            {
                ScanSession? loaded = null;
                Run(status, () => loaded = SessionStore.Load(load, status));
                session = loaded!;
                if (session.SourceLength != disk.Length)
                    throw new InvalidOperationException($"The session was saved for a source of {Fmt.Size(session.SourceLength)} ({session.SourcePath}) but '{disk.Path}' is {Fmt.Size(disk.Length)}. Use the same source it was scanned from.");
                if (a.Has("--deep") && !session.DeepScanDone)
                    Run(status, () => new ScanEngine(disk, session).DeepScan(opts, Ctl, status));
            }
            else
            {
                session = NewSession(disk);
                var s2 = session;
                Run(status, () =>
                {
                    var engine = new ScanEngine(disk, s2);
                    if (a.Has("--deep")) engine.DeepScan(opts, Ctl, status); else engine.QuickScan(opts, Ctl, status);
                });
            }
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("Cancelled during scan - nothing was recovered.");
            return 1;
        }
        PrintSummary(session, disk);

        var selected = new List<RecoveredItem>();
        foreach (var it in session.Snapshot())
        {
            if (it.IsDirectory) continue;
            if (a.Has("--deleted-only") && !it.IsDeleted) continue;
            if (types != null && !types.Contains(it.Extension)) continue;
            if (globs != null)
            {
                string? path = null;
                bool ok = false;
                foreach (var g in globs)
                {
                    if (g.IsMatch(it.Name)) { ok = true; break; }
                    path ??= session.GetPath(it);
                    if (g.IsMatch(path)) { ok = true; break; }
                }
                if (!ok) continue;
            }
            selected.Add(it);
        }
        Console.WriteLine($"Selected for recovery: {selected.Count} files ({Fmt.Size(selected.Sum(f => Math.Max(0, f.Size)))})");
        if (selected.Count == 0) { Console.WriteLine("Nothing to recover."); return 0; }

        var ropts = new RecoveryOptions
        {
            DestinationFolder = outDir,
            KeepFolderStructure = !a.Has("--flat"),
            SkipZeroFilled = a.Has("--skip-zero"),
            RestoreTimestamps = true,
            OnConflict = ConflictMode.Rename,
            WriteReport = true,
        };
        var rstatus = new OperationStatus();
        RecoveryResult? result = null;
        try
        {
            Run(rstatus, () => result = new RecoveryEngine(disk, session).Recover(selected, ropts, Ctl, rstatus));
        }
        catch (InvalidOperationException ex)
        {
            Console.Error.WriteLine("error: " + ex.Message);
            return 1;
        }
        var r = result!;
        cancelled = r.Cancelled;
        Console.WriteLine($"Recovered: {r.Recovered}  Failed: {r.Failed}  Skipped: {r.Skipped}  All-zero: {r.ZeroFilled}  Written: {Fmt.Size(r.BytesWritten)}");
        if (r.ReportPath != null) Console.WriteLine($"Report: {r.ReportPath}");
        foreach (var e in r.Errors.Take(20)) Console.Error.WriteLine("  " + e);
        if (r.Errors.Count > 20) Console.Error.WriteLine($"  ... and {r.Errors.Count - 20} more (see the report)");
        if (disk.BadSectorCount > 0) Console.WriteLine($"Unreadable sectors encountered: {disk.BadSectorCount}");
        if (cancelled) { Console.Error.WriteLine("Cancelled - recovery is partial."); return 1; }
        return r.Failed > 0 && r.Recovered == 0 ? 1 : 0;
    }

    private static int CmdPartitions(ParsedArgs a)
    {
        using var disk = DiskReader.Open(a.Positional[0]);
        Console.WriteLine($"Source: {disk.Path} ({Fmt.Size(disk.Length)}, {disk.SectorSize} bytes/sector)");
        var parts = PartitionReader.Read(disk);
        Console.WriteLine(parts.Count == 0 ? "Partition table: no partitions found" : "Partition table:");
        foreach (var p in parts) Console.WriteLine("  " + p.DisplayName);
        var gaps = UnallocatedSpace.Find(disk.Length, parts);
        if (gaps.Count == 0) Console.WriteLine("Unallocated space: none");
        else
        {
            Console.WriteLine(parts.Count == 0 ? "Unallocated space: the whole disk is unallocated" : "Unallocated space:");
            foreach (var (off, len) in gaps) Console.WriteLine($"  {Fmt.Size(len)} at {Fmt.Size(off)} (offset {off})");
        }
        var found = LostPartitionProbe.Probe(disk, parts, Ctl);
        if (found.Count == 0)
            Console.WriteLine("Lost partitions: none found at the usual places. Run 'scan --deep' to check every sector.");
        else
        {
            Console.WriteLine("Lost partitions found:");
            foreach (var p in found) Console.WriteLine($"  {p.DisplayName} (offset {p.Offset})");
        }
        return 0;
    }


    // ------------------------------------------------------------------ restore-table / undo-table (the only commands that write to a source)

    private static int CmdRestoreTable(ParsedArgs a)
    {
        string? backup = a.Get("--backup");
        if (string.IsNullOrWhiteSpace(backup)) throw new ArgException("restore-table needs --backup <file>");
        if (a.Has("--gpt") && a.Has("--mbr")) throw new ArgException("use either --gpt or --mbr, not both");
        string src = a.Positional[0];

        using var disk = DiskReader.Open(src);
        Console.WriteLine($"Source: {disk.Path} ({Fmt.Size(disk.Length)}, {disk.SectorSize} bytes/sector)");

        List<PartitionInfo> lost;
        string? load = a.Get("--load");
        if (load != null)
        {
            var session = SessionStore.Load(load, null);
            if (session.SourceLength != disk.Length)
            {
                Console.Error.WriteLine($"refused: the session was saved for a source of {Fmt.Size(session.SourceLength)} ({session.SourcePath}) but '{disk.Path}' is {Fmt.Size(disk.Length)}.");
                return 2;
            }
            lock (session.Partitions) lost = session.Partitions.Where(p => p.IsLost).ToList();
        }
        else
        {
            var known = PartitionReader.Read(disk);
            lost = LostPartitionProbe.Probe(disk, known, Ctl);
        }
        var cands = PartitionTableWriter.Candidates(lost);
        if (cands.Count == 0)
        {
            Console.Error.WriteLine("refused: no lost NTFS/FAT/exFAT partitions were found. Run 'partitions' or 'scan --deep' first.");
            return 2;
        }
        Console.WriteLine("Lost partitions found:");
        for (int i = 0; i < cands.Count; i++)
            Console.WriteLine($"  {i + 1}. {FsNames.Of(cands[i].FileSystem)}{(string.IsNullOrEmpty(cands[i].Label) ? "" : $" \"{cands[i].Label}\"")} - {Fmt.Size(cands[i].Length)} at {Fmt.Size(cands[i].Offset)} (offset {cands[i].Offset})");

        List<PartitionInfo> selected;
        if (a.Get("--select") is string selText)
        {
            selected = new List<PartitionInfo>();
            foreach (var tok in SplitList(selText, ','))
            {
                if (!int.TryParse(tok, out int n) || n < 1 || n > cands.Count) throw new ArgException($"--select: '{tok}' is not a partition number from the list (1-{cands.Count})");
                if (selected.Contains(cands[n - 1])) throw new ArgException($"--select: partition {n} is listed twice");
                selected.Add(cands[n - 1]);
            }
            if (selected.Count == 0) throw new ArgException("--select is empty");
        }
        else selected = PartitionTableWriter.DefaultSelection(cands);

        var entries = new List<RestoreEntry>();
        foreach (var p in selected)
        {
            var e = RestoreEntry.From(p);
            e.Type = PartitionTableWriter.SuggestType(disk, p);
            entries.Add(e);
        }
        if (a.Get("--type") is string typeText)
        {
            foreach (var tok in SplitList(typeText, ','))
            {
                int eq = tok.IndexOf('=');
                if (eq < 1 || !int.TryParse(tok[..eq], out int n) || n < 1 || n > cands.Count) throw new ArgException($"--type: '{tok}' must look like 1=efi");
                int idx = selected.IndexOf(cands[n - 1]);
                if (idx < 0) throw new ArgException($"--type: partition {n} is not selected");
                entries[idx].Type = tok[(eq + 1)..].Trim().ToLowerInvariant() switch
                {
                    "basic" or "data" => RestorePartType.BasicData,
                    "efi" or "esp" => RestorePartType.EfiSystem,
                    "recovery" => RestorePartType.Recovery,
                    _ => throw new ArgException($"--type: unknown type in '{tok}' (basic, efi, recovery)"),
                };
            }
        }

        int secSize = disk.IsDevice ? disk.SectorSize : 512;
        TableStyle style = a.Has("--gpt") ? TableStyle.Gpt : a.Has("--mbr") ? TableStyle.Mbr
            : PartitionTableWriter.SuggestStyle(disk.Length, secSize, entries);

        RestorePlan plan;
        try { plan = PartitionTableWriter.BuildPlan(disk, style, entries); }
        catch (InvalidOperationException ex) { Console.Error.WriteLine("refused: " + ex.Message); return 2; }
        string? berr = PartitionTableRestorer.CheckBackupPath(backup, plan.TargetPath);
        if (berr != null) { Console.Error.WriteLine("refused: " + berr); return 2; }

        Console.WriteLine();
        Console.WriteLine(plan.Describe());
        Console.WriteLine($"Backup file: {Path.GetFullPath(backup)}");
        bool yes = a.Has("--yes"), force = a.Has("--force");
        if (plan.RequiresForce && !force)
        {
            Console.Error.WriteLine("refused: some sectors to be overwritten contain data that is not an empty partition table. They would be saved in the backup; add --force if you are sure.");
            return 2;
        }
        if (!yes)
        {
            Console.WriteLine();
            Console.WriteLine("Dry run: nothing was written. Copy your most important files elsewhere first, then add --yes to apply.");
            return 0;
        }

        var status = new OperationStatus();
        RestoreResult? res = null;
        _writing = true;
        try { Run(status, () => res = PartitionTableRestorer.Apply(plan, backup, force, status)); }
        finally { _writing = false; }
        return PrintRestoreResult(res!);
    }

    private static int PrintRestoreResult(RestoreResult res)
    {
        Console.WriteLine(res.Message);
        if (res.RolledBack) Console.WriteLine("The disk was rolled back to its previous state.");
        if (res.Success) return 0;
        return res.Refused ? 2 : 1;
    }

    private static int CmdUndoTable(ParsedArgs a)
    {
        string? backup = a.Get("--backup");
        if (string.IsNullOrWhiteSpace(backup)) throw new ArgException("undo-table needs --backup <file>");
        string src = a.Positional[0];
        TableBackupInfo info;
        try { info = PartitionTableRestorer.ReadBackup(backup); }
        catch (InvalidDataException ex) { Console.Error.WriteLine("refused: " + ex.Message); return 2; }
        Console.WriteLine($"Backup: {Path.GetFullPath(backup)} (made {info.CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss} for {info.TargetPath})");
        Console.WriteLine($"Disk: {Fmt.Size(info.DiskLength)}, {info.SectorSize} bytes/sector, table written: {info.Style}, {info.Entries.Count} partition(s), {info.Ranges.Count} sector range(s) to put back.");
        if (!a.Has("--yes"))
        {
            Console.WriteLine("Dry run: nothing was written. Add --yes to put the original sectors back on " + src + ".");
            return 0;
        }
        var status = new OperationStatus();
        RestoreResult? res = null;
        _writing = true;
        try { Run(status, () => res = PartitionTableRestorer.Undo(backup, src, a.Has("--force"), status)); }
        finally { _writing = false; }
        return PrintRestoreResult(res!);
    }

    private static int CmdImage(ParsedArgs a)
    {
        string src = a.Positional[0], dest = a.Positional[1];
        using var disk = DiskReader.Open(src);
        string full = Path.GetFullPath(dest);
        if (DeviceGuard.IsSameDisk(full, disk.Path))
            throw new InvalidOperationException("The image file would be written to the disk being imaged. Choose a different drive.");
        var status = new OperationStatus();
        var sw = Stopwatch.StartNew();
        Run(status, () => DiskImager.CreateImage(disk, full, 0, disk.Length, a.Has("--resume"), Ctl, status));
        Console.WriteLine($"Image written: {full} ({Fmt.Size(disk.Length)} in {Fmt.Duration(sw.Elapsed)})");
        if (disk.BadSectorCount > 0) Console.WriteLine($"Unreadable sectors (zero-filled in the image): {disk.BadSectorCount}");
        return 0;
    }
}
