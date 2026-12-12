// Writes (Apply) and reverts (Undo) a planned partition table. The only code that ever writes to a source.
// Order of events in Apply: validate -> open target -> re-check -> write + verify backup file -> write table ->
// verify -> (rollback on any failure) -> tell Windows. See docs/M9-restore-table.md.
using System.Security.Cryptography;
using System.Text;
using OpenSalvage.Core.IO;

namespace OpenSalvage.Core.Partitions;

public sealed class RestoreResult
{
    public bool Success;
    public bool RolledBack;
    public bool WindowsNotified;
    /// <summary>True when the request was refused by a rule before anything was written (Success is false).</summary>
    public bool Refused;
    /// <summary>Undo only: refused because some sectors match neither the backup's original nor its written bytes; force overrides.</summary>
    public bool NeedsForce;
    public string Message = "";
    public List<string> Log = new();
}

public sealed class TableBackupInfo
{
    public string TargetPath = "";
    public long DiskLength;
    public int SectorSize;
    public string Style = "";
    public DateTime CreatedUtc;
    public List<RestoreEntry> Entries = new();
    public List<(long Offset, int Length)> Ranges = new();
}

public static class PartitionTableRestorer
{
    public const string BackupExtension = ".osptbak";
    static readonly byte[] Magic = "OSPTBAK1"u8.ToArray();
    const int MaxBackupBytes = 64 << 20;

    sealed class BackupData
    {
        public TableBackupInfo Info = new();
        public List<(long Offset, byte[] Original, byte[] Written)> Ranges = new();
    }

    // ------------------------------------------------------------------ paths

    public static string SuggestBackupPath(string targetPath)
    {
        string name;
        if (targetPath.StartsWith(@"\\.\", StringComparison.Ordinal)) name = targetPath[4..];
        else name = Path.GetFileNameWithoutExtension(targetPath);
        foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        if (name.Length == 0) name = "disk";
        string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        return Path.Combine(docs, "OpenSalvage", $"partition-table-backup-{name}-{DateTime.Now:yyyyMMdd-HHmmss}{BackupExtension}");
    }

    static string TextPath(string fullBackup) => fullBackup + ".txt";   // never replaces the backup's own file

    /// <summary>Null when the backup file may be created; otherwise a plain-language reason.</summary>
    public static string? CheckBackupPath(string backupPath, string targetPath)
    {
        if (string.IsNullOrWhiteSpace(backupPath)) return "Choose where to save the backup file.";
        string full;
        try { full = Path.GetFullPath(backupPath.Trim()); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        { return "The backup file name is not valid."; }
        if (full.StartsWith(@"\\.\", StringComparison.Ordinal) || full.StartsWith(@"\\?\", StringComparison.Ordinal))
            return "The backup must be a normal file, not a device path.";
        if (Directory.Exists(full)) return "The backup path is a folder; give a file name.";
        string? dir = Path.GetDirectoryName(full);
        if (string.IsNullOrEmpty(dir)) return "The backup file name is not valid.";
        string? root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && !Directory.Exists(root)) return $"The drive {root} does not exist.";
        if (!Path.GetExtension(full).Equals(BackupExtension, StringComparison.OrdinalIgnoreCase))
            return $"The backup file name must end in {BackupExtension}.";
        string txt = TextPath(full);
        string? targetFull = null;
        if (SectorTarget.CheckPath(targetPath, out bool isDevice) == null && !isDevice)
        {
            try { targetFull = Path.GetFullPath(targetPath.Trim()); } catch { }
        }
        if (targetFull != null &&
            (full.Equals(targetFull, StringComparison.OrdinalIgnoreCase) || txt.Equals(targetFull, StringComparison.OrdinalIgnoreCase)))
            return "The backup file must not be the disk image that is being changed.";
        if (File.Exists(full) || File.Exists(txt))
            return "A file with this name already exists. Choose a new name so an earlier backup is never overwritten.";
        if (targetPath.StartsWith(@"\\.\", StringComparison.Ordinal) && DeviceGuard.IsSameDisk(full, targetPath))
            return "The backup must be saved on a different drive than the disk being changed.";
        return null;
    }

    // ------------------------------------------------------------------ backup file

    static void PutString(BinaryWriter w, string? s)
    {
        var b = Encoding.UTF8.GetBytes(s ?? "");
        w.Write(b.Length); w.Write(b);
    }

    static string GetString(BinaryReader r)
    {
        int n = r.ReadInt32();
        if (n < 0 || n > 1 << 16 || n > r.BaseStream.Length - r.BaseStream.Position) throw new InvalidDataException("bad string");
        return Encoding.UTF8.GetString(r.ReadBytes(n));
    }

    static byte[] BuildBackup(RestorePlan plan, List<(long Offset, byte[] Original, byte[] Written)> ranges)
    {
        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, Encoding.UTF8, true))
        {
            w.Write(Magic);
            w.Write(1);
            w.Write(DateTime.UtcNow.Ticks);
            PutString(w, plan.TargetPath);
            w.Write(plan.DiskLength);
            w.Write(plan.SectorSize);
            PutString(w, plan.Style == TableStyle.Gpt ? "GPT" : "MBR");
            w.Write(plan.Entries.Count);
            foreach (var e in plan.Entries)
            {
                w.Write(e.Offset); w.Write(e.Length); w.Write((int)e.FileSystem); PutString(w, e.Label); w.Write((int)e.Type);
            }
            w.Write(ranges.Count);
            foreach (var (off, orig, wr) in ranges)
            {
                w.Write(off); w.Write(orig.Length); w.Write(orig); w.Write(wr);
            }
        }
        byte[] body = ms.ToArray();
        var all = new byte[body.Length + 32];
        body.CopyTo(all, 0);
        SHA256.HashData(body).CopyTo(all, body.Length);
        return all;
    }

    static BackupData ParseBackup(byte[] file, string pathForMessage)
    {
        try
        {
            if (file.Length < Magic.Length + 32 + 8 || !file.AsSpan(0, 8).SequenceEqual(Magic))
                throw new InvalidDataException("This is not an OpenSalvage partition-table backup.");
            if (!SHA256.HashData(file.AsSpan(0, file.Length - 32)).AsSpan().SequenceEqual(file.AsSpan(file.Length - 32)))
                throw new InvalidDataException("The backup file is damaged (checksum mismatch).");
            using var ms = new MemoryStream(file, 0, file.Length - 32, false);
            using var r = new BinaryReader(ms, Encoding.UTF8);
            r.ReadBytes(8);
            if (r.ReadInt32() != 1) throw new InvalidDataException("Unsupported backup version.");
            var d = new BackupData();
            var info = d.Info;
            info.CreatedUtc = new DateTime(r.ReadInt64(), DateTimeKind.Utc);
            info.TargetPath = GetString(r);
            info.DiskLength = r.ReadInt64();
            info.SectorSize = r.ReadInt32();
            info.Style = GetString(r);
            if (info.Style != "GPT" && info.Style != "MBR") throw new InvalidDataException("Unknown table style in the backup.");
            int s = info.SectorSize;
            if (s < 512 || s > 4096 || (s & (s - 1)) != 0 || info.DiskLength <= 0 || info.DiskLength % s != 0)
                throw new InvalidDataException("The backup describes an impossible disk.");
            int ec = r.ReadInt32();
            if (ec < 0 || ec > 128) throw new InvalidDataException("Bad entry count.");
            for (int i = 0; i < ec; i++)
            {
                var e = new RestoreEntry { Offset = r.ReadInt64(), Length = r.ReadInt64(), FileSystem = (FsType)r.ReadInt32() };
                string lab = GetString(r);
                e.Label = lab.Length == 0 ? null : lab;
                e.Type = (RestorePartType)r.ReadInt32();
                info.Entries.Add(e);
            }
            int rc = r.ReadInt32();
            if (rc < 1 || rc > 16) throw new InvalidDataException("Bad range count.");
            var style = info.Style == "GPT" ? TableStyle.Gpt : TableStyle.Mbr;
            var allowed = PartitionTableWriter.TableRegions(style, info.DiskLength, s);
            for (int i = 0; i < rc; i++)
            {
                long off = r.ReadInt64(); int len = r.ReadInt32();
                if (len <= 0 || len > 1 << 20 || len % s != 0 || off < 0 || off % s != 0 || off + len > info.DiskLength)
                    throw new InvalidDataException("A range in the backup is invalid.");
                if (!allowed.Any(a => off >= a.Start && off + len <= a.End))
                    throw new InvalidDataException("A range in the backup is outside the partition-table area.");
                if (len > ms.Length - ms.Position) throw new InvalidDataException("The backup is truncated.");
                var orig = r.ReadBytes(len);
                var wr = r.ReadBytes(len);
                if (orig.Length != len || wr.Length != len) throw new InvalidDataException("The backup is truncated.");
                d.Ranges.Add((off, orig, wr));
                info.Ranges.Add((off, len));
            }
            if (ms.Position != ms.Length) throw new InvalidDataException("The backup has unexpected extra data.");
            return d;
        }
        catch (Exception ex) when (ex is EndOfStreamException or ArgumentException or OverflowException)
        {
            throw new InvalidDataException($"The backup file '{pathForMessage}' is damaged.", ex);
        }
    }

    static BackupData ReadBackupFull(string backupPath)
    {
        FileInfo fi;
        try { fi = new FileInfo(backupPath); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        { throw new InvalidDataException("The backup file name is not valid."); }
        if (!fi.Exists) throw new InvalidDataException($"The backup file '{backupPath}' does not exist.");
        if (fi.Length > MaxBackupBytes) throw new InvalidDataException("This file is too large to be a partition-table backup.");
        return ParseBackup(File.ReadAllBytes(fi.FullName), backupPath);
    }

    public static TableBackupInfo ReadBackup(string backupPath) => ReadBackupFull(backupPath).Info;

    static string DescribeBackup(RestorePlan plan, string backupFull, IEnumerable<string> entryLines)
    {
        var sb = new StringBuilder();
        sb.AppendLine("OpenSalvage - partition table backup");
        sb.AppendLine($"Created: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"Disk: {plan.TargetPath} ({Fmt.Size(plan.DiskLength)}, {plan.SectorSize} bytes per sector)");
        sb.AppendLine($"New partition table: {(plan.Style == TableStyle.Gpt ? "GPT" : "MBR")}");
        sb.AppendLine("Partitions:");
        foreach (var l in entryLines) sb.AppendLine("  " + l);
        sb.AppendLine();
        sb.AppendLine($"The file {Path.GetFileName(backupFull)} holds the original bytes of every sector that was changed.");
        sb.AppendLine("To undo the restore (the disk goes back to the state it had before):");
        sb.AppendLine($"  OpenSalvageCli undo-table {plan.TargetPath} --backup \"{backupFull}\" --yes");
        sb.AppendLine("or use Tools > Undo a partition-table restore in OpenSalvage. Keep this file until you are sure everything is fine.");
        return sb.ToString();
    }

    // ------------------------------------------------------------------ Apply

    static RestoreResult Refuse(RestoreResult r, string msg)
    {
        r.Success = false; r.Refused = true; r.Message = msg;
        return r;
    }

    static bool SameBytes(byte[] a, byte[] b) => a.AsSpan().SequenceEqual(b);

    public static RestoreResult Apply(RestorePlan plan, string backupPath, bool force = false, OperationStatus? status = null)
    {
        var res = new RestoreResult();
        void Log(string m) { res.Log.Add(m); status?.AddLog(m); }
        try
        {
            return ApplyCore(plan, backupPath, force, status, res, Log);
        }
        catch (InvalidOperationException ex) { return Refuse(res, ex.Message); }
        catch (Exception ex)
        {
            res.Success = false;
            res.Message = "The partition table was not written: " + ex.Message;
            Log(res.Message);
            return res;
        }
    }

    static string? ValidatePlan(RestorePlan plan)
    {
        if (plan == null) return "No plan.";
        string? perr = SectorTarget.CheckPath(plan.TargetPath, out bool dev);
        if (perr != null) return perr;
        if (dev != plan.IsDevice) return "The plan does not match its target type.";
        string? verr = PartitionTableWriter.Validate(plan.DiskLength, plan.SectorSize, plan.Style, plan.Entries);
        if (verr != null) return verr;
        if (plan.Writes.Count == 0 || plan.Writes.Count > 16) return "The plan contains no writes.";
        if (plan.BeforeSha256.Length != 32) return "The plan has no fingerprint of the current disk contents.";
        var allowed = PartitionTableWriter.TableRegions(plan.Style, plan.DiskLength, plan.SectorSize);
        foreach (var w in plan.Writes)
        {
            int s = plan.SectorSize;
            if (w.Data == null || w.Data.Length == 0 || w.Data.Length % s != 0 || w.Offset < 0 || w.Offset % s != 0 || w.Offset + w.Data.Length > plan.DiskLength)
                return "The plan contains a write that is not whole sectors.";
            if (!allowed.Any(a => w.Offset >= a.Start && w.Offset + w.Data.Length <= a.End))
                return "The plan contains a write outside the partition-table sectors; refusing.";
        }
        for (int i = 0; i < plan.Writes.Count; i++)
            for (int j = i + 1; j < plan.Writes.Count; j++)
            {
                var a = plan.Writes[i]; var b = plan.Writes[j];
                if (a.Offset < b.Offset + b.Data.Length && b.Offset < a.Offset + a.Data.Length) return "The plan contains overlapping writes.";
            }
        return null;
    }

    static RestoreResult ApplyCore(RestorePlan plan, string backupPath, bool force, OperationStatus? status, RestoreResult res, Action<string> Log)
    {
        string? err = ValidatePlan(plan);
        if (err != null) return Refuse(res, err);
        if (plan.RequiresForce && !force)
            return Refuse(res, $"{plan.NonEmptyTargetSectors} sector(s) that would be overwritten contain data that is not an empty partition table. " +
                               "They are saved in the backup, but this needs your explicit confirmation (force).");
        err = CheckBackupPath(backupPath, plan.TargetPath);
        if (err != null) return Refuse(res, err);
        string backupFull = Path.GetFullPath(backupPath.Trim());

        status?.SetPhase("Checking the disk", 0);
        using var target = SectorTarget.Open(plan.TargetPath);
        if (target.Length != plan.DiskLength || target.SectorSize != plan.SectorSize)
            return Refuse(res, "The disk size or sector size is not what the plan was made for. Scan again.");
        target.SetAllowed(PartitionTableWriter.TableRegions(plan.Style, target.Length, target.SectorSize));

        var ranges = new List<(long Offset, byte[] Original, byte[] Written)>();
        using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            foreach (var w in plan.Writes)
            {
                var cur = target.Read(w.Offset, w.Data.Length);
                sha.AppendData(cur);
                ranges.Add((w.Offset, cur, w.Data));
            }
            if (!sha.GetHashAndReset().AsSpan().SequenceEqual(plan.BeforeSha256))
                return Refuse(res, "The disk changed after the plan was made (the sectors to be overwritten are not what they were). Nothing was written; make a new plan.");
        }
        using (var rd = DiskReader.Open(plan.TargetPath))
        {
            err = PartitionTableWriter.CheckCurrentTable(rd, plan.Style);
            if (err != null) return Refuse(res, err);
        }
        if (plan.Style == TableStyle.Mbr)
        {
            int s = target.SectorSize;
            foreach (long lba in new[] { 1L, target.Length / s - 1 })
                if (target.Read(lba * s, s).AsSpan(0, 8).SequenceEqual("EFI PART"u8))
                    return Refuse(res, "The disk still holds an old GPT header, which Windows would use instead of an MBR. Choose GPT.");
        }

        // ---- backup first
        status?.SetPhase("Saving the backup", 0);
        var entryLines = plan.Entries.Select(e => $"{FsNames.Of(e.FileSystem)}{(string.IsNullOrEmpty(e.Label) ? "" : $" \"{e.Label}\"")}, offset {e.Offset}, {Fmt.Size(e.Length)}");
        byte[] backup = BuildBackup(plan, ranges);
        string tmp = backupFull + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(backupFull)!);
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                fs.Write(backup);
                fs.Flush(true);
            }
            if (!SHA256.HashData(File.ReadAllBytes(tmp)).AsSpan().SequenceEqual(SHA256.HashData(backup)))
                throw new IOException("the backup file could not be read back correctly");
            File.Move(tmp, backupFull);
            ParseBackup(File.ReadAllBytes(backupFull), backupFull);
        }
        catch (Exception ex)
        {
            try { File.Delete(tmp); } catch { }
            res.Message = $"The backup file could not be saved ({ex.Message}). Nothing was written to the disk.";
            Log(res.Message);
            return res;
        }
        Log($"Backup saved and verified: {backupFull}");
        try   // the description is a convenience: it never overwrites anything and never stops the restore
        {
            using var tf = new FileStream(TextPath(backupFull), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            tf.Write(Encoding.UTF8.GetPreamble());
            tf.Write(Encoding.UTF8.GetBytes(DescribeBackup(plan, backupFull, entryLines)));
        }
        catch (Exception ex) { Log($"Note: the description file could not be written ({ex.Message}); the backup itself is fine."); }

        // ---- write
        status?.SetPhase("Writing the partition table", plan.Writes.Count);
        int attempted = 0;
        string? failure = null;
        try
        {
            foreach (var w in plan.Writes)
            {
                attempted++;
                target.Write(w.Offset, w.Data);
                Log($"Wrote {w.What} ({w.Data.Length / target.SectorSize} sector(s) at sector {w.Offset / target.SectorSize}).");
                if (status != null) Interlocked.Increment(ref status.Done);
            }
            target.Flush();

            // ---- verify
            status?.SetPhase("Verifying", 0);
            foreach (var w in plan.Writes)
                if (!SameBytes(target.Read(w.Offset, w.Data.Length), w.Data))
                    throw new IOException($"verification failed: {w.What} does not read back as written");
            using var rd = DiskReader.Open(plan.TargetPath);
            var parts = PartitionReader.Read(rd).Where(p => !p.TypeName.Equals("Microsoft reserved", StringComparison.OrdinalIgnoreCase)).ToList();
            if (parts.Count != plan.Entries.Count) throw new IOException($"verification failed: the new table lists {parts.Count} partition(s), expected {plan.Entries.Count}");
            for (int i = 0; i < parts.Count; i++)
                if (parts[i].Offset != plan.Entries[i].Offset || parts[i].Length != plan.Entries[i].Length)
                    throw new IOException($"verification failed: partition {i + 1} is not where it should be");
        }
        catch (Exception ex)
        {
            failure = ex.Message;
        }

        if (failure != null)
        {
            Log("Failed: " + failure + ". Restoring the original sectors...");
            string? rbErr = Rollback(target, ranges, attempted);
            if (plan.IsDevice) res.WindowsNotified = target.NotifyWindows();
            if (rbErr == null)
            {
                res.RolledBack = true;
                res.Message = $"The partition table could not be written correctly ({failure}). Everything was put back exactly as it was.";
            }
            else
            {
                res.Message = $"The partition table could not be written correctly ({failure}), and putting the original sectors back also failed ({rbErr}). " +
                              $"Your original sectors are saved in the backup file '{backupFull}'; run undo-table with it (or Tools > Undo a partition-table restore).";
            }
            Log(res.Message);
            return res;
        }

        status?.SetPhase("Telling Windows", 0);
        res.WindowsNotified = plan.IsDevice && target.NotifyWindows();
        if (plan.IsDevice && !res.WindowsNotified) Log("Windows could not be told to re-read the table; unplug and re-attach the disk or restart if it does not appear.");
        res.Success = true;
        res.Message = $"The {(plan.Style == TableStyle.Gpt ? "GPT" : "MBR")} partition table was written and verified ({plan.Entries.Count} partition(s)). Backup: {backupFull}. " +
                      "If Windows offers to format or repair the drive, click Cancel.";
        Log(res.Message);
        return res;
    }

    /// <summary>Writes the original bytes back (reverse order), flushes and verifies. Null when the read-back proves the disk
    /// holds the original bytes (even if a write call itself threw, e.g. a write-protected disk that never changed), else the reason.</summary>
    static string? Rollback(SectorTarget target, List<(long Offset, byte[] Original, byte[] Written)> ranges, int attempted)
    {
        int n = Math.Min(attempted, ranges.Count);
        string? writeErr = null;
        for (int i = n - 1; i >= 0; i--)
        {
            try { target.Write(ranges[i].Offset, ranges[i].Original); }
            catch (Exception ex) { writeErr ??= ex.Message; }
        }
        try { target.Flush(); } catch (Exception ex) { writeErr ??= ex.Message; }
        string? verifyErr = null;
        for (int i = 0; i < n; i++)
        {
            try
            {
                if (!SameBytes(target.Read(ranges[i].Offset, ranges[i].Original.Length), ranges[i].Original))
                    verifyErr ??= writeErr ?? "the original sectors do not read back";
            }
            catch (Exception ex) { verifyErr ??= ex.Message; }
        }
        return verifyErr;
    }

    // ------------------------------------------------------------------ Undo

    public static RestoreResult Undo(string backupPath, string targetPath, bool force = false, OperationStatus? status = null)
    {
        var res = new RestoreResult();
        void Log(string m) { res.Log.Add(m); status?.AddLog(m); }
        try
        {
            string? perr = SectorTarget.CheckPath(targetPath, out _);
            if (perr != null) return Refuse(res, perr);
            BackupData bd;
            try { bd = ReadBackupFull(backupPath); }
            catch (InvalidDataException ex) { return Refuse(res, ex.Message); }
            var info = bd.Info;
            status?.SetPhase("Checking the disk", 0);
            using var target = SectorTarget.Open(targetPath);
            if (target.Length != info.DiskLength || target.SectorSize != info.SectorSize)
                return Refuse(res, $"This backup was made for a disk of {Fmt.Size(info.DiskLength)} ({info.SectorSize} bytes per sector) but the target is {Fmt.Size(target.Length)} ({target.SectorSize} bytes per sector). Wrong disk?");
            var style = info.Style == "GPT" ? TableStyle.Gpt : TableStyle.Mbr;
            target.SetAllowed(PartitionTableWriter.TableRegions(style, target.Length, target.SectorSize));
            if (!info.TargetPath.Equals(targetPath.Trim(), StringComparison.OrdinalIgnoreCase))
                Log($"Note: the backup was made on {info.TargetPath}; you are undoing it on {targetPath}.");

            // Every range must hold either its original or its written bytes. A mix of both is what a crash, a failed
            // rollback or an interrupted undo leaves behind, and undoing it is safe. Anything else needs force.
            bool allOriginal = true, allKnown = true;
            foreach (var (off, orig, wr) in bd.Ranges)
            {
                var cur = target.Read(off, orig.Length);
                bool isOrig = SameBytes(cur, orig);
                if (!isOrig) allOriginal = false;
                if (!isOrig && !SameBytes(cur, wr)) allKnown = false;
            }
            if (allOriginal)
            {
                return Refuse(res, "The disk already has its original sectors; there is nothing to undo. Nothing was written.");
            }
            if (!allKnown && !force)
            {
                res.NeedsForce = true;
                return Refuse(res, "The partition table on the disk is not the one this backup created (it was changed since, or this is a different disk). Nothing was written. Use force only if you are sure.");
            }

            status?.SetPhase("Restoring the original sectors", bd.Ranges.Count);
            string? failure = null;
            try
            {
                for (int i = bd.Ranges.Count - 1; i >= 0; i--)   // LBA 0 first, so the disk turns RAW at once
                {
                    target.Write(bd.Ranges[i].Offset, bd.Ranges[i].Original);
                    Log($"Restored {bd.Ranges[i].Original.Length / target.SectorSize} sector(s) at sector {bd.Ranges[i].Offset / target.SectorSize}.");
                    if (status != null) Interlocked.Increment(ref status.Done);
                }
                target.Flush();
                foreach (var (off, orig, _) in bd.Ranges)
                    if (!SameBytes(target.Read(off, orig.Length), orig)) throw new IOException("the original sectors do not read back");
            }
            catch (Exception ex) { failure = ex.Message; }
            if (target.IsDevice) res.WindowsNotified = target.NotifyWindows();
            if (failure != null)
            {
                res.Message = $"Undo did not complete ({failure}). Run it again with the same backup file '{backupPath}' (a half-finished undo can be finished; if it is refused, the CLI option --force overrides).";
                Log(res.Message);
                return res;
            }
            res.Success = true;
            res.Message = "The original sectors were put back and verified. The disk is as it was before the restore.";
            Log(res.Message);
            return res;
        }
        catch (InvalidOperationException ex) { return Refuse(res, ex.Message); }
        catch (Exception ex)
        {
            res.Success = false;
            res.Message = "Undo failed: " + ex.Message;
            Log(res.Message);
            return res;
        }
    }
}
