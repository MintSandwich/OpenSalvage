using System.Text;
using OpenSalvage.Core.IO;

namespace OpenSalvage.Core.Recovery;

/// <summary>Copies selected items from the (read-only) source to a destination folder on another disk.</summary>
public sealed class RecoveryEngine
{
    private const int BlockSize = 1 << 20;
    private const int MaxRenameAttempts = 100000;

    private readonly IDiskReader _disk;
    private readonly ScanSession _session;

    public RecoveryEngine(IDiskReader disk, ScanSession session)
    {
        _disk = disk ?? throw new ArgumentNullException(nameof(disk));
        _session = session ?? throw new ArgumentNullException(nameof(session));
    }

    private enum Outcome { Recovered, Skipped, Failed }

    public RecoveryResult Recover(IReadOnlyList<RecoveredItem> files, RecoveryOptions options, OperationControl ctl, OperationStatus status)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(ctl);
        ArgumentNullException.ThrowIfNull(status);
        if (string.IsNullOrWhiteSpace(options.DestinationFolder))
            throw new InvalidOperationException("No destination folder was chosen. Pick a folder on a different drive than the one being recovered.");
        string dest;
        try { dest = Path.GetFullPath(options.DestinationFolder); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        { throw new InvalidOperationException("The destination folder path is not valid: " + ex.Message); }
        if (DeviceGuard.IsSameDisk(dest, _disk.Path))
            throw new InvalidOperationException("The destination is on the same disk that is being recovered. Writing there could overwrite the very data you want to recover. Choose a folder on a different drive.");
        try { Directory.CreateDirectory(dest); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        { throw new InvalidOperationException($"Cannot create the destination folder: {ex.Message}"); }

        var list = new List<RecoveredItem>(files.Count);
        long totalBytes = 0;
        foreach (var f in files)
            if (f != null && !f.IsDirectory) { list.Add(f); totalBytes += Math.Max(0, f.Size); }
        list.Sort(static (a, b) =>
        {
            long x = a.FirstDataOffset, y = b.FirstDataOffset;
            if (x < 0) x = long.MaxValue;
            if (y < 0) y = long.MaxValue;
            int c = x.CompareTo(y);
            return c != 0 ? c : a.Id.CompareTo(b.Id);
        });

        var result = new RecoveryResult();
        status.SetPhase("Recovering files", totalBytes);
        Interlocked.Exchange(ref status.ItemsTotal, list.Count);
        Interlocked.Exchange(ref status.ItemsDone, 0);

        StreamWriter? report = null;
        if (options.WriteReport)
        {
            try
            {
                string rp = Path.Combine(dest, $"OpenSalvage-report-{DateTime.Now:yyyyMMdd-HHmmss}.csv");
                for (int n = 1; File.Exists(rp) && n < 1000; n++) rp = Path.Combine(dest, $"OpenSalvage-report-{DateTime.Now:yyyyMMdd-HHmmss} ({n}).csv");
                report = new StreamWriter(new FileStream(rp, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16), new UTF8Encoding(true), 1 << 16) { NewLine = "\r\n" };
                report.WriteLine("Status,OriginalPath,SavedAs,Size,Deleted,Source,Quality,Note");
                result.ReportPath = rp;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                result.Errors.Add("Could not create the report file: " + ex.Message);
                report = null;
            }
        }

        long doneBase = 0;
        int sinceFlush = 0;
        try
        {
            foreach (var item in list)
            {
                string original = SafePath(item);
                string? savedAs = null;
                string note = item.Note ?? "";
                string statusText;
                long badBefore = _disk.BadSectorCount;
                try
                {
                    ctl.Checkpoint();
                    status.Detail = item.Name;
                    var outcome = CopyOne(item, dest, options, ctl, status, doneBase, out savedAs, out bool allZero, out string? err);
                    long badDelta = Math.Max(0, _disk.BadSectorCount - badBefore);
                    if (badDelta > 0)
                    {
                        Interlocked.Add(ref status.BadSectors, badDelta);
                        note = Join(note, $"{badDelta} unreadable sector(s) were replaced by zeros - file may be damaged");
                    }
                    switch (outcome)
                    {
                        case Outcome.Recovered:
                            result.Recovered++;
                            result.BytesWritten += Math.Max(0, item.Size);
                            if (allZero) { result.ZeroFilled++; note = Join(note, "content is entirely zero"); }
                            statusText = allZero ? "Recovered (all zero)" : "Recovered";
                            break;
                        case Outcome.Skipped:
                            result.Skipped++;
                            statusText = "Skipped";
                            if (err != null) note = Join(note, err);
                            break;
                        default:
                            result.Failed++;
                            Interlocked.Increment(ref status.Errors);
                            statusText = "Failed";
                            note = Join(note, err ?? "unknown error");
                            result.Errors.Add($"{original}: {err}");
                            status.AddLog($"Failed: {original}: {err}");
                            break;
                    }
                }
                catch (OperationCanceledException)
                {
                    result.Cancelled = true;
                    WriteRow(report, "Cancelled", original, null, item, note);
                    status.AddLog("Recovery cancelled.");
                    break;
                }
                catch (DeviceLostException ex)
                {
                    result.Errors.Add("The source device was lost: " + ex.Message);
                    status.AddLog("Source device lost: " + ex.Message);
                    WriteRow(report, "Failed", original, null, item, Join(note, "source device lost"));
                    throw;
                }
                catch (IOException ex) when (IsDiskFull(ex))
                {
                    result.Failed++;
                    Interlocked.Increment(ref status.Errors);
                    string msg = "The destination disk is full. Recovery stopped; free some space or choose another destination.";
                    result.Errors.Add(msg);
                    status.AddLog(msg);
                    WriteRow(report, "Failed", original, null, item, Join(note, "destination disk full"));
                    break;
                }

                WriteRow(report, statusText, original, savedAs, item, note);
                doneBase += Math.Max(0, item.Size);
                Interlocked.Exchange(ref status.Done, doneBase);
                Interlocked.Increment(ref status.ItemsDone);
                if (++sinceFlush >= 200) { sinceFlush = 0; TryFlush(report); }
            }
        }
        finally
        {
            if (report != null)
            {
                try { report.Dispose(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { result.Errors.Add("Could not finish the report file: " + ex.Message); }
            }
        }
        status.Detail = "";
        status.Phase = result.Cancelled ? "Recovery cancelled" : "Recovery complete";
        return result;
    }

    private Outcome CopyOne(RecoveredItem item, string dest, RecoveryOptions options, OperationControl ctl, OperationStatus status,
        long doneBase, out string? savedAs, out bool allZero, out string? error)
    {
        savedAs = null; allZero = false; error = null;
        FileStream? fs = null;
        string? target = null;
        bool keep = false;
        try
        {
            string wanted;
            try { wanted = BuildTarget(item, dest, options); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            { error = "invalid target path: " + ex.Message; return Outcome.Failed; }

            try { Directory.CreateDirectory(Path.GetDirectoryName(wanted)!); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                if (ex is IOException io && IsDiskFull(io)) throw;
                error = "cannot create folder: " + ex.Message; return Outcome.Failed;
            }

            try { fs = OpenTarget(wanted, options.OnConflict, out target); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                if (ex is IOException io && IsDiskFull(io)) throw;
                error = "cannot create file: " + ex.Message; return Outcome.Failed;
            }
            if (fs == null) { error = "target exists"; savedAs = wanted; return Outcome.Skipped; }

            long size = Math.Max(0, item.Size);
            bool zero = true;
            long written = 0;
            var buf = new byte[BlockSize];
            using (var src = ItemReader.Open(_disk, item))
            {
                while (written < size)
                {
                    ctl.Checkpoint();
                    int want = (int)Math.Min(BlockSize, size - written);
                    int n = src.Read(buf, 0, want);
                    if (n <= 0) break;
                    if (zero && buf.AsSpan(0, n).IndexOfAnyExcept((byte)0) >= 0) zero = false;
                    fs.Write(buf, 0, n);
                    written += n;
                    Interlocked.Exchange(ref status.Done, doneBase + written);
                }
            }
            fs.Flush();
            fs.Dispose(); fs = null;

            allZero = zero && size > 0;
            if (allZero && options.SkipZeroFilled)
            {
                TryDelete(target);
                error = "content is entirely zero (skipped)";
                savedAs = null;
                return Outcome.Skipped;
            }

            if (options.RestoreTimestamps)
            {
                try
                {
                    if (item.CreatedUtcTicks > 0) File.SetCreationTimeUtc(target!, new DateTime(item.CreatedUtcTicks, DateTimeKind.Utc));
                    if (item.ModifiedUtcTicks > 0) File.SetLastWriteTimeUtc(target!, new DateTime(item.ModifiedUtcTicks, DateTimeKind.Utc));
                }
                catch { /* timestamps are best effort */ }
            }
            keep = true;
            savedAs = target;
            return Outcome.Recovered;
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not DeviceLostException && !(ex is IOException io0 && IsDiskFull(io0)))
        {
            error = ex.Message;
            return Outcome.Failed;
        }
        finally
        {
            fs?.Dispose();
            // Not kept = failure, cancellation, device loss or skipped zero file: never leave a partial file behind.
            if (!keep && target != null) TryDelete(target);
        }
    }


    private string BuildTarget(RecoveredItem item, string dest, RecoveryOptions options)
    {
        string path;
        if (options.KeepFolderStructure)
        {
            var chain = _session.GetChain(item);
            path = dest;
            foreach (var c in chain) path = Path.Combine(path, FileNameSanitizer.Sanitize(c.Name));
            if (chain.Count == 0 || chain[^1].Id != item.Id) path = Path.Combine(path, FileNameSanitizer.Sanitize(item.Name));
        }
        else path = Path.Combine(dest, FileNameSanitizer.Sanitize(item.Name));
        string full = Path.GetFullPath(path);
        string root = dest.EndsWith(Path.DirectorySeparatorChar) ? dest : dest + Path.DirectorySeparatorChar;
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("target escapes the destination folder");
        return full;
    }

    /// <summary>Opens the target honouring the conflict mode. Returns null when Skip applies to an existing file.</summary>
    private static FileStream? OpenTarget(string wanted, ConflictMode mode, out string? actual)
    {
        actual = null;
        if (mode == ConflictMode.Overwrite)
        {
            var f = new FileStream(wanted, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
            actual = wanted;
            return f;
        }
        string dir = Path.GetDirectoryName(wanted)!;
        string stem = Path.GetFileNameWithoutExtension(wanted);
        string ext = Path.GetExtension(wanted);
        string cand = wanted;
        for (int i = 0; i < MaxRenameAttempts; i++)
        {
            try
            {
                var f = new FileStream(cand, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16);
                actual = cand;
                return f;
            }
            catch (IOException) when (File.Exists(cand) || Directory.Exists(cand))
            {
                if (mode == ConflictMode.Skip) return null;
            }
            cand = Path.Combine(dir, $"{stem} ({i + 1}){ext}");
        }
        throw new IOException("Too many files with the same name: " + wanted);
    }

    private string SafePath(RecoveredItem item)
    {
        try { return _session.GetPath(item); } catch (Exception ex) when (ex is not OperationCanceledException) { return item.Name; }
    }

    private static string Join(string a, string b) => a.Length == 0 ? b : a + "; " + b;

    private static bool IsDiskFull(IOException ex) =>
        ex.HResult == unchecked((int)0x80070070) || ex.HResult == unchecked((int)0x80070027);

    private static void TryDelete(string? path)
    {
        if (path == null) return;
        try { File.Delete(path); } catch { /* best effort */ }
    }

    private static void TryFlush(StreamWriter? w)
    {
        try { w?.Flush(); } catch (IOException) { }
    }

    private static void WriteRow(StreamWriter? w, string status, string original, string? savedAs, RecoveredItem item, string note)
    {
        if (w == null) return;
        try
        {
            w.WriteLine(string.Join(',',
                CsvExporter.Field(status), CsvExporter.Field(original), CsvExporter.Field(savedAs ?? ""),
                Math.Max(0, item.Size).ToString(), item.IsDeleted ? "Yes" : "No", item.Source.ToString(), item.Quality.ToString(),
                CsvExporter.Field(note)));
        }
        catch (IOException) { /* report is best effort */ }
    }
}
