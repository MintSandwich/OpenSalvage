using System.Diagnostics;
using OpenSalvage.Core;
using OpenSalvage.Core.IO;
using OpenSalvage.Core.Partitions;

namespace OpenSalvage;

public sealed partial class MainForm
{
    private sealed class SourceEntry
    {
        public DeviceInfo? Info;
        public int Kind;                 // 0 = placeholder, 1 = device/image, 2 = "Open disk image file…"
        public string Text = "";
        public override string ToString() => Text;
    }

    private sealed class ScopeEntry
    {
        public string Text = "";
        public long Start;
        public long End = -1;
        public override string ToString() => Text;
    }

    private const string ImageFilter =
        "Disk images (*.img;*.dd;*.raw;*.bin;*.iso;*.vhd;*.001)|*.img;*.dd;*.raw;*.bin;*.iso;*.vhd;*.001|All files (*.*)|*.*";

    private bool _suppressSrc, _infoDismissed, _devicesLoading;
    private int _currentSourceIndex;
    private bool? _elevated;
    private List<DeviceInfo> _devices = new();
    private readonly List<DeviceInfo> _images = new();
    private List<PartitionInfo> _probedParts = new();
    private DeviceInfo? _currentInfo;
    private OperationControl? _probeCtl;
    private const string SearchingText = "Searching unallocated space for lost partitions…";
    private const string ReadyText = "Ready — run a Quick Scan or Deep Scan";
    private readonly ToolTip _bannerTip = new();
    private string? _lostNotice;
    private bool _lostNoticeDismissed;

    // ------------------------------------------------------------------ device list

    private async Task RefreshDevicesAsync()
    {
        if (_devicesLoading || AnyOperationRunning) return;
        _devicesLoading = true;
        FillSources("Detecting drives…");
        var disks = new List<DeviceInfo>();
        var vols = new List<DeviceInfo>();
        string? err1 = null, err2 = null;
        try
        {
            await Task.Run(() =>
            {
                try { disks = DeviceEnumerator.GetPhysicalDisks(); }
                catch (Exception ex) when (ex is not OperationCanceledException) { err1 = ex.Message; }
                try { vols = DeviceEnumerator.GetVolumes(); }
                catch (Exception ex) when (ex is not OperationCanceledException) { err2 = ex.Message; }
            });
        }
        finally { _devicesLoading = false; }
        if (_closing) return;
        _devices = new List<DeviceInfo>(disks);
        _devices.AddRange(vols);
        FillSources(null);
        if (err1 != null) Log("Could not list physical disks: " + err1);
        if (err2 != null) Log("Could not list volumes: " + err2);
        if (err1 == null && err2 == null) Log($"Found {disks.Count} physical disk(s) and {vols.Count} volume(s).");
        UpdateBanner();
    }

    private static string DeviceText(DeviceInfo d)
    {
        string name = string.IsNullOrWhiteSpace(d.DisplayName) ? d.Path : d.DisplayName;
        string prefix = d.Kind == DeviceKind.PhysicalDisk ? "🖴 " : d.Kind == DeviceKind.Volume ? "▭ " : "📀 ";
        return prefix + name + (d.IsSystemDisk && !name.Contains("SYSTEM DISK", StringComparison.Ordinal) ? "  — SYSTEM DISK" : "");
    }

    private void FillSources(string? placeholder)
    {
        _suppressSrc = true;
        try
        {
            var items = _srcCombo.Items;
            items.Clear();
            items.Add(new SourceEntry { Kind = 0, Text = placeholder ?? "Select a drive to recover from…" });
            foreach (var d in _devices) items.Add(new SourceEntry { Kind = 1, Info = d, Text = DeviceText(d) });
            foreach (var d in _images) items.Add(new SourceEntry { Kind = 1, Info = d, Text = DeviceText(d) });
            int sel = 0;
            if (_reader != null && _currentInfo != null)
            {
                for (int i = 0; i < items.Count; i++)
                    if (items[i] is SourceEntry se && se.Info != null && string.Equals(se.Info.Path, _currentInfo.Path, StringComparison.OrdinalIgnoreCase)) { sel = i; break; }
                if (sel == 0)
                {
                    items.Add(new SourceEntry { Kind = 1, Info = _currentInfo, Text = DeviceText(_currentInfo) });
                    sel = items.Count - 1;
                }
            }
            items.Add(new SourceEntry { Kind = 2, Text = "📂 Open disk image file…" });
            _srcCombo.SelectedIndex = sel;
            _currentSourceIndex = sel;
        }
        finally { _suppressSrc = false; }
    }

    private async void OnSourceChanged(object? sender, EventArgs e)
    {
        if (_suppressSrc) return;
        var entry = _srcCombo.SelectedItem as SourceEntry;
        _suppressSrc = true;
        try { if (_currentSourceIndex >= 0 && _currentSourceIndex < _srcCombo.Items.Count) _srcCombo.SelectedIndex = _currentSourceIndex; }
        finally { _suppressSrc = false; }
        if (entry == null || entry.Kind == 0) return;
        try
        {
            if (entry.Kind == 2) await BrowseImageAsync();
            else if (entry.Info != null) await TryOpenSourceAsync(entry.Info);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            MessageBox.Show(this, ex.Message, "OpenSalvage", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    // ------------------------------------------------------------------ opening a source

    /// <summary>Command line: "OpenSalvage.exe &lt;path&gt;" opens an image file or a \.\ device path as if chosen in the source combo.</summary>
    private async Task OpenStartupSourceAsync(string arg)
    {
        try
        {
            if (arg.StartsWith(@"\\.\", StringComparison.Ordinal))
            {
                var kind = arg.Contains("PhysicalDrive", StringComparison.OrdinalIgnoreCase) ? DeviceKind.PhysicalDisk : DeviceKind.Volume;
                await TryOpenSourceAsync(new DeviceInfo { Path = arg, DisplayName = arg, Kind = kind });
                return;
            }
            string full = System.IO.Path.GetFullPath(arg);
            if (!File.Exists(full))
            {
                MessageBox.Show(this, "The source given on the command line was not found:\r\n" + full, "OpenSalvage", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            await OpenImageFileAsync(full);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (!_closing) MessageBox.Show(this, ex.Message, "OpenSalvage", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async Task BrowseImageAsync()
    {
        if (AnyOperationRunning)
        {
            MessageBox.Show(this, "Stop the current operation before changing the source.", "OpenSalvage", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        using var dlg = new OpenFileDialog { Title = "Open a disk image", Filter = ImageFilter, CheckFileExists = true };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        await OpenImageFileAsync(dlg.FileName);
    }

    private async Task<bool> OpenImageFileAsync(string path)
    {
        DeviceInfo info;
        try { info = await Task.Run(() => DeviceEnumerator.DescribeImageFile(path)); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            info = new DeviceInfo { Path = path, DisplayName = System.IO.Path.GetFileName(path), Kind = DeviceKind.ImageFile };
        }
        return await TryOpenSourceAsync(info);
    }

    private async Task<bool> TryOpenSourceAsync(DeviceInfo info)
    {
        if (AnyOperationRunning)
        {
            MessageBox.Show(this, "Stop the current operation before changing the source.", "OpenSalvage", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return false;
        }
        if (!await ConfirmDiscardAsync()) return false;
        if (AnyOperationRunning || _closing) return false;

        SetIdleText($"Opening {info.DisplayName}…");
        DiskReader reader;
        try { reader = await Task.Run(() => DiskReader.Open(info.Path)); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            string hint = ex is UnauthorizedAccessException || !(_elevated ??= DeviceEnumerator.IsElevated())
                ? "\r\n\r\nAccess was denied. Physical drives and volumes can only be read when OpenSalvage runs as administrator — use \"Restart as administrator\"."
                : "";
            MessageBox.Show(this, $"Cannot open \"{info.DisplayName}\":\r\n{ex.Message}{hint}", "OpenSalvage", MessageBoxButtons.OK, MessageBoxIcon.Error);
            SetIdleText("Ready");
            return false;
        }
        if (_closing) { reader.Dispose(); return false; }
        var session = new ScanSession
        {
            SourcePath = info.Path,
            SourceDescription = string.IsNullOrWhiteSpace(info.DisplayName) ? info.Path : info.DisplayName,
            SourceLength = reader.Length,
            SectorSize = reader.SectorSize,
        };
        InstallSource(reader, info, session);
        return true;
    }

    /// <summary>Makes reader/session current and resets every results view. UI thread, no operation running.</summary>
    private void InstallSource(DiskReader? reader, DeviceInfo info, ScanSession session)
    {
        try { _preview.Clear(); } catch (ObjectDisposedException) { }
        try { _probeCtl?.Cancel(); } catch (ObjectDisposedException) { }
        _probeCtl = null;
        var old = _reader;
        _reader = reader;
        try { old?.Dispose(); } catch (Exception) { }
        ResetResultsUi();
        _session = session;
        _currentInfo = info;
        _infoDismissed = false;
        _lostNotice = null;
        _restoreNotice = null; _restoreDismissed = false;
        _lostNoticeDismissed = false;
        _probedParts = new List<PartitionInfo>();
        if (info.Kind == DeviceKind.ImageFile && !_images.Any(d => string.Equals(d.Path, info.Path, StringComparison.OrdinalIgnoreCase)))
            _images.Add(info);
        FillSources(null);
        RebuildScope();
        if (reader != null) Log($"Source opened: {session.SourceDescription} ({Fmt.Size(reader.Length)}, {reader.SectorSize} bytes/sector, {(reader.IsDevice ? "device" : "image file")}). The source is only read, except for the optional partition-table restore; recovered files are copied to a folder you choose.");
        else Log($"Session loaded without its source ({session.SourcePath}): browsing only, scanning/recovery/preview are disabled.");
        SetIdleText(reader != null ? "Ready — run a Quick Scan or Deep Scan" : "Session loaded (source not available)");
        _needAdopt = true;
        UpdateBanner();
        UpdateUiState();
        if (reader != null) _ = ReadPartitionsAsync(reader, session);
    }

    private async Task ReadPartitionsAsync(DiskReader reader, ScanSession session)
    {
        List<PartitionInfo> parts;
        try { parts = await Task.Run(() => PartitionReader.Read(reader)); }
        catch (DeviceLostException ex)
        {
            if (ReferenceEquals(session, _session) && !_closing) ReportDeviceLost(ex);
            return;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (ReferenceEquals(session, _session) && !_closing) Log("Could not read the partition table: " + ex.Message);
            return;
        }
        if (_closing || !ReferenceEquals(session, _session)) return;
        _probedParts = parts;
        RebuildScope();
        foreach (var p in parts) Log(p.DisplayName);

        var gaps = UnallocatedSpace.Find(reader.Length, parts);
        if (gaps.Count == 0) return;
        long gapTotal = gaps.Sum(g => g.Length);
        Log(parts.Count == 0
            ? $"No partition table — the whole disk ({Fmt.Size(reader.Length)}) is unallocated. This is what diskpart \"clean\" or a lost partition table looks like; the files are usually still there. Searching for lost partitions…"
            : $"{Fmt.Size(gapTotal)} of unallocated space — searching it for lost partitions…");
        if (!AnyOperationRunning) SetIdleText(SearchingText);
        var ctl = new OperationControl();
        _probeCtl = ctl;
        List<PartitionInfo> found;
        try
        {
            found = await Task.Run(() => LostPartitionProbe.Probe(reader, parts, ctl));
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { return; }
        catch (DeviceLostException ex)
        {
            if (ReferenceEquals(session, _session) && !_closing) { ReportDeviceLost(ex); ResetSearchingText(); }
            return;
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(session, _session) && !_closing) { Log("Lost-partition search failed: " + ex.Message); ResetSearchingText(); }
            return;
        }
        finally
        {
            if (ReferenceEquals(_probeCtl, ctl)) _probeCtl = null;
            try { ctl.Dispose(); } catch (Exception) { }
        }
        if (_closing || !ReferenceEquals(session, _session)) return;
        var added = new List<PartitionInfo>();
        foreach (var p in found)
            if (!_probedParts.Any(x => x.Offset == p.Offset)) { _probedParts.Add(p); added.Add(p); }
        if (added.Count > 0)
        {
            RebuildScope();
            foreach (var p in added) Log(p.DisplayName);
            _lostNotice = $"Found {added.Count} lost partition(s) in the unallocated space: {string.Join("; ", added.Select(p => p.DisplayName))}. Run a Quick Scan to list their files with their original names and folders.";
        }
        else if (parts.Count == 0)
            _lostNotice = "This disk has no partitions (all unallocated) and no lost partition was found at the usual places. Run Deep Scan — it checks every sector for lost partitions and also finds files by their content.";
        _lostNoticeDismissed = false;
        ResetSearchingText();
        UpdateBanner();
    }

    private void ResetSearchingText()
    {
        if (!AnyOperationRunning && _idleText == SearchingText) SetIdleText(ReadyText);
    }

    private void RebuildScope()
    {
        long keepStart = -1, keepEnd = -2;
        if (_scopeCombo.SelectedItem is ScopeEntry cur) { keepStart = cur.Start; keepEnd = cur.End; }
        var list = new List<PartitionInfo>();
        lock (_session.Partitions) list.AddRange(_session.Partitions);
        foreach (var p in _probedParts)
            if (!list.Any(x => x.Offset == p.Offset)) list.Add(p);
        list.Sort((a, b) => a.Offset.CompareTo(b.Offset));
        var entries = new List<ScopeEntry>();
        foreach (var p in list)
            entries.Add(new ScopeEntry { Text = p.DisplayName, Start = p.Offset, End = p.Offset + p.Length });
        long srcLen = _reader?.Length ?? _session.SourceLength;
        if (srcLen > 0)
            foreach (var (off, len) in UnallocatedSpace.Find(srcLen, list))
                entries.Add(new ScopeEntry { Text = $"Unallocated space — {Fmt.Size(len)} at {Fmt.Size(off)}", Start = off, End = off + len });
        entries.Sort((a, b) => a.Start.CompareTo(b.Start));
        _scopeCombo.Items.Clear();
        _scopeCombo.Items.Add(new ScopeEntry { Text = "Entire device", Start = 0, End = -1 });
        foreach (var e in entries) _scopeCombo.Items.Add(e);
        int sel = 0;
        for (int i = 0; i < _scopeCombo.Items.Count; i++)
            if (_scopeCombo.Items[i] is ScopeEntry se && se.Start == keepStart && se.End == keepEnd) { sel = i; break; }
        _scopeCombo.SelectedIndex = sel;
    }

    private void ReportDeviceLost(Exception ex)
    {
        Log("DEVICE LOST: " + ex.Message);
        MessageBox.Show(this,
            "The source device is no longer available:\r\n" + ex.Message +
            "\r\n\r\nReconnect it and select it again. Results found so far are kept and can be saved as a session.",
            "Device lost", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private async Task<bool> ConfirmDiscardAsync()
    {
        if (_session.ItemCount == 0) return true;
        var r = MessageBox.Show(this,
            $"The current results ({_session.FileCount:N0} files) will be discarded.\r\n\r\n" +
            "Save the session first so you can reload it later?\r\n\r\nYes = save first    No = discard    Cancel = keep the current results",
            "Discard current results?", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
        if (r == DialogResult.Cancel) return false;
        if (r == DialogResult.No) return true;
        return await SaveSessionAsync();
    }

    // ------------------------------------------------------------------ banner

    private static bool LooksLikeSsd(DeviceInfo d)
    {
        string s = (d.Model ?? "") + " " + (d.BusType ?? "");
        return s.Contains("SSD", StringComparison.OrdinalIgnoreCase) || s.Contains("NVMe", StringComparison.OrdinalIgnoreCase);
    }

    private bool ShowingLostNotice =>
        _lostNotice != null && !_lostNoticeDismissed && _elevated.HasValue
        && (_elevated.Value || (_currentInfo != null && _currentInfo.Kind == DeviceKind.ImageFile));

    private void UpdateBanner()
    {
        _elevated ??= DeviceEnumerator.IsElevated();
        bool needAdmin = !_elevated.Value && (_currentInfo == null || _currentInfo.Kind != DeviceKind.ImageFile);
        if (needAdmin)
        {
            _banner.BackColor = Color.FromArgb(255, 244, 191);
            _bannerText.Text = "Not running as administrator — physical drives cannot be read.";
            _bannerBtn.Text = "Restart as administrator";
            _bannerBtn.Tag = null;
            _bannerBtn.Visible = true;
            _bannerClose.Visible = false;
            _banner.Visible = true;
            FitBannerHeight();
        }
        else if (_restoreNotice != null && !_restoreDismissed)
        {
            _banner.BackColor = Color.FromArgb(220, 244, 220);
            _bannerText.Text = _restoreNotice;
            _bannerBtn.Visible = false;
            _bannerClose.Visible = true;
            _banner.Visible = true;
            FitBannerHeight();
        }
        else if (ShowingLostNotice)
        {
            _banner.BackColor = Color.FromArgb(220, 244, 220);
            _bannerText.Text = _lostNotice!;
            _bannerBtn.Text = "Restore partition table…";
            _bannerBtn.Tag = "restore";
            _bannerBtn.Visible = RestoreOffered;
            _bannerClose.Visible = true;
            _banner.Visible = true;
            FitBannerHeight();
        }
        else if (_currentInfo != null && !_infoDismissed && (_currentInfo.IsSystemDisk || LooksLikeSsd(_currentInfo)))
        {
            _banner.BackColor = Color.FromArgb(221, 236, 250);
            _bannerText.Text = "Never save recovered files to the drive you are recovering from — it can overwrite the very files you want back. " +
                               (LooksLikeSsd(_currentInfo) ? "On SSDs deleted data is often erased by TRIM; stop using the drive now. " : "Use an external disk as the destination.");
            _bannerBtn.Visible = false;
            _bannerClose.Visible = true;
            _banner.Visible = true;
            FitBannerHeight();
        }
        else _banner.Visible = false;
    }

    /// <summary>Wraps the banner text and grows the banner so the whole text is readable; the full text is also the tooltip.</summary>
    private void FitBannerHeight()
    {
        string text = _bannerText.Text;
        _bannerTip.SetToolTip(_bannerText, text);
        int w = _banner.ClientSize.Width - _banner.Padding.Horizontal - (_bannerBtn.Visible ? _bannerBtn.Width : 0) - (_bannerClose.Visible ? _bannerClose.Width : 0);
        if (w < 100) return;
        var sz = TextRenderer.MeasureText(text, _bannerText.Font, new Size(w, int.MaxValue), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
        int h = Math.Max(34, sz.Height + _banner.Padding.Vertical + 6);
        if (_banner.Height != h) _banner.Height = h;
    }

    private void RestartAsAdmin()
    {
        if (AnyOperationRunning)
        {
            MessageBox.Show(this, "Stop the current operation first.", "OpenSalvage", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(Application.ExecutablePath) { UseShellExecute = true, Verb = "runas" });
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return; // user declined the UAC prompt
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            MessageBox.Show(this, ex.Message, "OpenSalvage", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        _closeApproved = true;
        Close();
    }
}
