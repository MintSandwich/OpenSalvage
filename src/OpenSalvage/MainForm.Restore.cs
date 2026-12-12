// M9 — restore / undo of the partition table. This is the ONLY code in the app that writes to a source; the writing itself is done
// by PartitionTableRestorer (Core). Here: menu handlers, the background operation, and the refresh afterwards.
using OpenSalvage.Core;
using OpenSalvage.Core.IO;
using OpenSalvage.Core.Partitions;

namespace OpenSalvage;

public sealed partial class MainForm
{
    private ToolStripMenuItem _miRestoreTable = null!, _miUndoTable = null!;
    private string? _restoreNotice;
    private bool _tableWriteRunning, _restoreDismissed;

    private void DismissBanner()
    {
        if (_restoreNotice != null && !_restoreDismissed) _restoreDismissed = true;
        else if (ShowingLostNotice) _lostNoticeDismissed = true;
        else _infoDismissed = true;
    }

    private void BuildRestoreMenu(ToolStripMenuItem tools)
    {
        _miRestoreTable = Mi("Restore partition table (undo clean)…", (_, _) => _ = RestoreTableAsync());
        _miUndoTable = Mi("Undo a partition-table restore…", (_, _) => _ = UndoTableAsync());
        tools.DropDownItems.Add(new ToolStripSeparator());
        tools.DropDownItems.Add(_miRestoreTable);
        tools.DropDownItems.Add(_miUndoTable);
    }

    /// <summary>Only a physical disk or an image file can get a new table; never a volume.</summary>
    private bool RestoreSourceOk =>
        _reader != null && _currentInfo != null && _currentInfo.Kind is DeviceKind.PhysicalDisk or DeviceKind.ImageFile
        && !(_reader.Path.StartsWith(@"\\.\", StringComparison.Ordinal) && !_reader.Path.Contains("PhysicalDrive", StringComparison.OrdinalIgnoreCase));

    private void UpdateRestoreUiState(bool idle)
    {
        En(idle && RestoreSourceOk, _miRestoreTable, _miUndoTable);
        if (_bannerBtn.Enabled != idle) _bannerBtn.Enabled = idle;
    }

    private List<PartitionInfo> RestoreCandidates()
    {
        var all = new List<PartitionInfo>();
        lock (_session.Partitions) all.AddRange(_session.Partitions);
        all.AddRange(_probedParts);
        return PartitionTableWriter.Candidates(all);
    }

    /// <summary>True when the lost-partition banner should offer "Restore partition table…".</summary>
    private bool RestoreOffered => RestoreSourceOk && RestoreCandidates().Any(p => p.IsLost);

    private bool CheckRestorePrereq()
    {
        if (_reader == null || !RestoreSourceOk)
        {
            Info("Open a physical disk or a disk image as the source first. A partition table can only be written to a whole disk, not to a single drive letter.");
            return false;
        }
        if (AnyOperationRunning) { Info("Another operation is running. Stop it first."); return false; }
        if (_probeCtl != null)
        {
            Info("OpenSalvage is still searching the disk for lost partitions. Wait until the search has finished, then try again.");
            return false;
        }
        return true;
    }

    // ------------------------------------------------------------------ restore

    /// <summary>Menu / banner entry point: never lets an exception vanish into an unobserved task.</summary>
    private async Task RestoreTableAsync()
    {
        try { await RestoreTableCoreAsync(); }
        catch (DeviceLostException ex) when (!_closing) { ReportDeviceLost(ex); }
        catch (Exception ex) when (!_closing)
        {
            Log("Restoring the partition table failed: " + ex.Message);
            MessageBox.Show(this, "The partition table could not be restored:\r\n\r\n" + ex.Message + "\r\n\r\nThe disk was not changed unless the activity log says otherwise.",
                "OpenSalvage", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private async Task UndoTableAsync()
    {
        try { await UndoTableCoreAsync(); }
        catch (DeviceLostException ex) when (!_closing) { ReportDeviceLost(ex); }
        catch (Exception ex) when (!_closing)
        {
            Log("Undo failed: " + ex.Message);
            MessageBox.Show(this, "The undo could not be done:\r\n\r\n" + ex.Message, "Undo partition-table restore", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private async Task RestoreTableCoreAsync()
    {
        if (!CheckRestorePrereq()) return;
        var candidates = RestoreCandidates();
        if (candidates.Count == 0)
        {
            Info("No lost partitions were found on this disk, so there is nothing to restore.\r\n\r\nRun a Quick Scan or Deep Scan first; lost partitions that OpenSalvage finds are offered here.");
            return;
        }
        var reader = _reader!;
        var session = _session;
        RestorePlan plan;
        string backup;
        bool force;
        using (var dlg = new RestoreTableDialog(reader, candidates, session.SourceDescription))
        {
            if (dlg.ShowDialog(this) != DialogResult.OK || dlg.Plan == null) return;
            plan = dlg.Plan;
            backup = dlg.BackupPath;
            force = dlg.Force;
        }
        if (_closing || AnyOperationRunning || !ReferenceEquals(reader, _reader) || !ReferenceEquals(session, _session)) return;

        try { _probeCtl?.Cancel(); } catch (ObjectDisposedException) { }
        RestoreResult? res = null;
        _tableWriteRunning = true;
        bool ok;
        try
        {
            ok = await RunOperationAsync("Restoring the partition table", false,
                (ctl, st) => res = PartitionTableRestorer.Apply(plan, backup, force, st), false);
        }
        finally { _tableWriteRunning = false; }
        if (_closing) return;

        AfterTableWrite(reader, session);
        if (res == null)
        {
            if (!ok) Info("The partition table could not be restored. Check the activity log. If the disk looks different from before, undo with the backup file:\r\n" + backup);
            return;
        }
        if (res.Success)
        {
            string fix = "If Windows offers to format or repair the drive, click Cancel.";
            string undo = $"To undo: Tools > Undo a partition-table restore…, then choose the backup file:\r\n{backup}";
            Log($"Partition table restored ({plan.Entries.Count} partition(s)). Backup: {backup}");
            _restoreDismissed = false;
            _restoreNotice = $"Partition table restored ({plan.Entries.Count} partition(s)). {fix} " +
                             $"To undo, use Tools > Undo a partition-table restore with the backup file {backup}";
            _idleText = "Partition table restored";
            UpdateBanner();
            Info("The partition table was restored.\r\n\r\n" + res.Message +
                 (res.WindowsNotified ? "" : "\r\n\r\nIf the drive does not appear in Windows, unplug it and plug it in again (or restart the computer).") +
                 "\r\n\r\n" + fix + "\r\n\r\n" + undo);
        }
        else
        {
            Log("Restoring the partition table failed: " + res.Message);
            _idleText = res.Refused ? "Partition table not changed" : "Restoring the partition table failed";
            string head = res.Refused ? "Nothing was written to the disk." : res.RolledBack ? "The disk was put back as it was." : "The disk may have been changed.";
            MessageBox.Show(this,
                "The partition table could not be restored.\r\n\r\n" + res.Message + "\r\n\r\n" + head +
                (!res.Refused && !res.RolledBack ? $"\r\nThe backup file is here, use Tools > Undo a partition-table restore…:\r\n{backup}" : ""),
                "OpenSalvage", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    /// <summary>After any write attempt: forget cached sectors and read the partitions again.</summary>
    private void AfterTableWrite(DiskReader reader, ScanSession session)
    {
        try { reader.InvalidateCache(); } catch (ObjectDisposedException) { }
        _lostNotice = null;
        _lostNoticeDismissed = false;
        _probedParts = new List<PartitionInfo>();
        RebuildScope();
        _ = ReadPartitionsAsync(reader, session);
    }

    // ------------------------------------------------------------------ undo

    private async Task UndoTableCoreAsync()
    {
        if (!CheckRestorePrereq()) return;
        var reader = _reader!;
        var session = _session;
        string? startDir = null;
        try
        {
            string d = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "OpenSalvage");
            if (Directory.Exists(d)) startDir = d;
        }
        catch (ArgumentException) { }
        using var ofd = new OpenFileDialog
        {
            Title = "Choose the partition table backup to put back",
            Filter = "Partition table backup (*" + PartitionTableRestorer.BackupExtension + ")|*" + PartitionTableRestorer.BackupExtension + "|All files (*.*)|*.*",
            CheckFileExists = true,
        };
        if (startDir != null) ofd.InitialDirectory = startDir;
        if (ofd.ShowDialog(this) != DialogResult.OK) return;
        string backup = ofd.FileName;

        TableBackupInfo info;
        try { info = await Task.Run(() => PartitionTableRestorer.ReadBackup(backup)); }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, "This is not a usable backup file:\r\n" + ex.Message, "Undo partition-table restore", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (_closing || AnyOperationRunning || !ReferenceEquals(reader, _reader)) return;
        if (info.DiskLength != reader.Length)
        {
            MessageBox.Show(this,
                $"This backup was made for a disk of {Fmt.Size(info.DiskLength)} ({info.TargetPath}), but the open source is {Fmt.Size(reader.Length)}.\r\n\r\n" +
                "Open the disk this backup belongs to first. Nothing was changed.",
                "Undo partition-table restore", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"Put the original sectors back on:\r\n{reader.Path}");
        sb.AppendLine();
        sb.AppendLine($"Backup made {info.CreatedUtc.ToLocalTime():g} for {info.TargetPath}.");
        sb.AppendLine($"It undoes a {info.Style} partition table with {info.Entries.Count} partition(s).");
        sb.AppendLine();
        sb.AppendLine("Afterwards the drive looks as it did before the restore (no partition table). Your files are not touched.");
        sb.Append("Continue?");
        if (MessageBox.Show(this, sb.ToString(), "Undo partition-table restore", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;

        try { _probeCtl?.Cancel(); } catch (ObjectDisposedException) { }
        string target = reader.Path;
        RestoreResult? res = null;
        bool ok = false, force = false;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            res = null;
            bool f = force;
            _tableWriteRunning = true;
            try
            {
                ok = await RunOperationAsync("Undoing the partition-table restore", false,
                    (ctl, st) => res = PartitionTableRestorer.Undo(backup, target, f, st), false);
            }
            finally { _tableWriteRunning = false; }
            if (_closing) return;
            if (attempt == 0 && res != null && res.Refused && res.NeedsForce)
            {
                if (MessageBox.Show(this,
                        "The sectors on the disk are not the ones this backup created. The partition table was changed since, or this is a different disk.\r\n\r\n" +
                        "Nothing was written yet. Put the original sectors back anyway? This replaces whatever is in those sectors now.",
                        "Undo partition-table restore", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) break;
                force = true;
                continue;
            }
            break;
        }

        AfterTableWrite(reader, session);
        if (res == null)
        {
            if (!ok) Info("The undo failed. Check the activity log. A half-finished undo can be finished by choosing the same backup file again.");
            return;
        }
        if (res.Success)
        {
            Log("Partition-table restore undone from " + backup);
            _restoreDismissed = false;
            _restoreNotice = "The original partition sectors were put back (restore undone). Lost partitions can be restored again from Tools > Restore partition table.";
            _idleText = "Partition table restore undone";
            UpdateBanner();
            Info(res.Message + "\r\n\r\nIf Windows does not show the change, unplug the drive and plug it in again.");
        }
        else
        {
            Log("Undo failed: " + res.Message);
            _idleText = "Undo failed";
            MessageBox.Show(this, res.Message.Replace("Use force only if you are sure.", "To override it, run Undo again and answer Yes to the question, or use OpenSalvageCli undo-table --force.") + (res.Refused ? "\r\n\r\nNothing was written." : ""), "Undo partition-table restore", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }
}
