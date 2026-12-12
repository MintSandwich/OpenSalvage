// M8 — preview panel: image/text preview, hex view and details of one recovered item.
using System.Text;
using OpenSalvage.Core;
using OpenSalvage.Core.Recovery;

namespace OpenSalvage;

public sealed class PreviewPanel : UserControl
{
    private const int ZeroCheckBytes = 64 * 1024;
    private const int TextPreviewBytes = 256 * 1024;
    private const long MaxImageBytes = 64L * 1024 * 1024;
    private static readonly HashSet<string> ImageExts = new(StringComparer.OrdinalIgnoreCase)
        { "jpg", "jpeg", "png", "gif", "bmp", "tif", "tiff", "ico", "wmf", "emf" };

    private readonly Label _banner = new();
    private readonly Label _quality = new();
    private readonly TabControl _tabs = new();
    private readonly TabPage _tabPreview = new("Preview");
    private readonly TabPage _tabHex = new("Hex");
    private readonly TabPage _tabDetails = new("Details");
    private readonly PictureBox _picture = new();
    private readonly TextBox _text = new();
    private readonly Label _message = new();
    private readonly Panel _loadingPanel = new();
    private readonly ProgressBar _marquee = new();
    private readonly Label _loadingLabel = new();
    private readonly UiHexView _hex = new();
    private readonly ListView _details = new();

    private CancellationTokenSource? _cts;
    private int _callId;

    private sealed class LoadResult
    {
        public Stream? Stream;
        public Image? Image;
        public string? Text;
        public string? Message;
        public bool AllZero;
        public bool ImageFailed;
    }

    public PreviewPanel()
    {
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Segoe UI", 9f);

        _banner.Dock = DockStyle.Top;
        _banner.AutoSize = false;
        _banner.Height = 0;
        _banner.Padding = new Padding(8, 4, 8, 4);
        _banner.Visible = false;
        _banner.BackColor = Color.FromArgb(0xFF, 0xE0, 0xB2);
        _banner.ForeColor = Color.FromArgb(0x7A, 0x1F, 0x00);

        _quality.Dock = DockStyle.Top;
        _quality.AutoSize = false;
        _quality.Height = 22;
        _quality.Padding = new Padding(8, 0, 8, 0);
        _quality.TextAlign = ContentAlignment.MiddleLeft;
        _quality.Visible = false;

        _tabs.Dock = DockStyle.Fill;
        _tabs.TabPages.AddRange(new[] { _tabPreview, _tabHex, _tabDetails });

        _picture.Dock = DockStyle.Fill;
        _picture.SizeMode = PictureBoxSizeMode.Zoom;
        _picture.BackColor = Color.FromArgb(0x30, 0x30, 0x30);
        _picture.Visible = false;

        _text.Dock = DockStyle.Fill;
        _text.Multiline = true;
        _text.ReadOnly = true;
        _text.ScrollBars = ScrollBars.Both;
        _text.WordWrap = false;
        _text.Font = new Font("Consolas", 9.5f);
        _text.BackColor = SystemColors.Window;
        _text.Visible = false;

        _message.Dock = DockStyle.Fill;
        _message.TextAlign = ContentAlignment.MiddleCenter;
        _message.Padding = new Padding(16);
        _message.ForeColor = SystemColors.GrayText;
        _message.Text = "Select a file to preview";

        _loadingPanel.Dock = DockStyle.Fill;
        _loadingPanel.Visible = false;
        _loadingLabel.Text = "Loading preview…";
        _loadingLabel.AutoSize = true;
        _marquee.Style = ProgressBarStyle.Marquee;
        _marquee.MarqueeAnimationSpeed = 30;
        _marquee.Width = 220;
        _marquee.Height = 14;
        _loadingPanel.Controls.Add(_marquee);
        _loadingPanel.Controls.Add(_loadingLabel);
        _loadingPanel.Resize += (_, _) => CenterLoading();
        _loadingPanel.Layout += (_, _) => CenterLoading();

        _tabPreview.Controls.Add(_loadingPanel);
        _tabPreview.Controls.Add(_picture);
        _tabPreview.Controls.Add(_text);
        _tabPreview.Controls.Add(_message);

        _hex.Dock = DockStyle.Fill;
        _tabHex.Controls.Add(_hex);

        _details.Dock = DockStyle.Fill;
        _details.View = View.Details;
        _details.FullRowSelect = true;
        _details.GridLines = true;
        _details.HeaderStyle = ColumnHeaderStyle.Nonclickable;
        _details.MultiSelect = true;
        _details.Columns.Add("Property", 150);
        _details.Columns.Add("Value", 400);
        _details.Resize += (_, _) => FitDetailColumns();
        _tabDetails.Controls.Add(_details);

        Controls.Add(_tabs);
        Controls.Add(_quality);
        Controls.Add(_banner);
        ShowMessage("Select a file to preview");
    }

    private void CenterLoading()
    {
        int w = _loadingPanel.ClientSize.Width, h = _loadingPanel.ClientSize.Height;
        _loadingLabel.Location = new Point(Math.Max(0, (w - _loadingLabel.Width) / 2), Math.Max(0, h / 2 - _loadingLabel.Height - 4));
        _marquee.Location = new Point(Math.Max(0, (w - _marquee.Width) / 2), Math.Max(0, h / 2 + 4));
    }

    private void FitDetailColumns()
    {
        if (_details.Columns.Count < 2) return;
        int w = _details.ClientSize.Width - _details.Columns[0].Width - 4;
        if (w > 100) _details.Columns[1].Width = w;
    }

    public void Clear() => ShowItem(null, null, null);

    public void ShowItem(IDiskReader? disk, RecoveredItem? item, string? fullPath)
    {
        CancelPending();
        int id = Interlocked.Increment(ref _callId);
        ResetViews();

        if (item == null)
        {
            ShowMessage("Select a file to preview");
            return;
        }
        if (item.IsDirectory)
        {
            ShowMessage($"Folder: {item.Name}\r\n\r\nSelect a file to preview its contents.");
            FillDetails(disk, item, fullPath);
            ShowQuality(item);
            return;
        }

        FillDetails(disk, item, fullPath);
        ShowQuality(item);

        if (disk == null)
        {
            ShowMessage("The source drive is not open, so no preview is available.");
            return;
        }
        if (item.Size <= 0 && (item.ResidentData == null || item.ResidentData.Length == 0))
        {
            ShowMessage(item.Quality == Recoverability.NoData
                ? "No data location is known for this entry, so there is nothing to preview."
                : "This file is empty (0 bytes).");
            return;
        }

        ShowLoading();
        var cts = new CancellationTokenSource();
        _cts = cts;
        var token = cts.Token;
        Task.Run(() =>
        {
            LoadResult res;
            try { res = LoadItem(disk, item, token); }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { res = new LoadResult { Message = "The preview could not be loaded: " + ex.Message }; }
            if (token.IsCancellationRequested) { res.Stream?.Dispose(); res.Image?.Dispose(); return; }
            try
            {
                if (IsDisposed || !IsHandleCreated) { res.Stream?.Dispose(); res.Image?.Dispose(); return; }
                BeginInvoke(new Action(() =>
                {
                    if (IsDisposed || id != _callId || token.IsCancellationRequested)
                    {
                        res.Stream?.Dispose(); res.Image?.Dispose();
                        return;
                    }
                    Apply(item, res);
                }));
            }
            catch (InvalidOperationException) { res.Stream?.Dispose(); res.Image?.Dispose(); }
        });
    }

    // ---- background work ----
    private static LoadResult LoadItem(IDiskReader disk, RecoveredItem item, CancellationToken token)
    {
        var res = new LoadResult();
        Stream? stream = null;
        try
        {
            stream = ItemReader.Open(disk, item);
            long len = stream.Length;
            if (len <= 0) { res.Message = "This file is empty (0 bytes)."; stream.Dispose(); return res; }

            // read head (zero check + text detection)
            int headLen = (int)Math.Min(len, TextPreviewBytes);
            var head = new byte[headLen];
            int got = ReadFully(stream, head, headLen, token);
            bool allZero = true;
            int zc = Math.Min(got, ZeroCheckBytes);
            for (int i = 0; i < zc; i++) if (head[i] != 0) { allZero = false; break; }
            res.AllZero = allZero && got > 0;

            string ext = item.Extension;
            if (ImageExts.Contains(ext) && len <= MaxImageBytes && !res.AllZero)
            {
                token.ThrowIfCancellationRequested();
                stream.Seek(0, SeekOrigin.Begin);
                var ms = new MemoryStream((int)len);
                var buf = new byte[256 * 1024];
                long remaining = len;
                while (remaining > 0)
                {
                    token.ThrowIfCancellationRequested();
                    int n = stream.Read(buf, 0, (int)Math.Min(buf.Length, remaining));
                    if (n <= 0) break;
                    ms.Write(buf, 0, n);
                    remaining -= n;
                }
                ms.Position = 0;
                try { res.Image = Image.FromStream(ms); }
                catch (OperationCanceledException) { throw; }
                catch (Exception) { res.ImageFailed = true; }
            }
            else if (!res.AllZero && (item.Category == FileCategory.Text || LooksLikeText(head, Math.Min(got, 4096))))
            {
                string? text = DecodeText(head, got, out bool ok);
                if (ok && text != null)
                {
                    if (len > got) text += $"\r\n\r\n… (preview shows the first {Fmt.Size(got)} of {Fmt.Size(len)})";
                    res.Text = text;
                }
            }
            stream.Seek(0, SeekOrigin.Begin);
            res.Stream = stream;
            stream = null;
            return res;
        }
        finally { stream?.Dispose(); }
    }

    private static int ReadFully(Stream s, byte[] buf, int count, CancellationToken token)
    {
        int got = 0;
        while (got < count)
        {
            token.ThrowIfCancellationRequested();
            int n = s.Read(buf, got, count - got);
            if (n <= 0) break;
            got += n;
        }
        return got;
    }

    private static bool LooksLikeText(byte[] b, int n)
    {
        if (n <= 0) return false;
        if (HasBom(b, n, out _, out _)) return true;
        // UTF-16 without BOM: ASCII-range text has zero high bytes in alternate positions
        if (n >= 8 && LooksUtf16(b, n, out _)) return true;
        int ctrl = 0;
        for (int i = 0; i < n; i++)
        {
            byte c = b[i];
            if (c == 0) return false;
            if (c < 0x20 && c != '\t' && c != '\r' && c != '\n' && c != '\f' && c != 0x1B) ctrl++;
            else if (c == 0x7F) ctrl++;
        }
        if (ctrl * 50 > n) return false;
        // must decode as UTF-8 (tolerate a truncated last sequence)
        int end = n;
        for (int trim = 0; trim <= 3 && end > 0; trim++, end--)
        {
            try { new UTF8Encoding(false, true).GetCharCount(b, 0, end); return true; }
            catch (ArgumentException) { }
        }
        return false;
    }

    private static bool HasBom(byte[] b, int n, out Encoding? enc, out int skip)
    {
        enc = null; skip = 0;
        if (n >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF) { enc = new UTF8Encoding(false); skip = 3; return true; }
        if (n >= 2 && b[0] == 0xFF && b[1] == 0xFE) { enc = new UnicodeEncoding(false, false); skip = 2; return true; }
        if (n >= 2 && b[0] == 0xFE && b[1] == 0xFF) { enc = new UnicodeEncoding(true, false); skip = 2; return true; }
        return false;
    }

    private static bool LooksUtf16(byte[] b, int n, out bool bigEndian)
    {
        bigEndian = false;
        int pairs = n / 2, zeroEven = 0, zeroOdd = 0;
        for (int i = 0; i + 1 < n; i += 2)
        {
            if (b[i] == 0) zeroEven++;
            if (b[i + 1] == 0) zeroOdd++;
        }
        if (pairs < 4) return false;
        if (zeroOdd * 10 >= pairs * 8 && zeroEven * 10 <= pairs) return true;           // LE ASCII-ish
        if (zeroEven * 10 >= pairs * 8 && zeroOdd * 10 <= pairs) { bigEndian = true; return true; }
        return false;
    }

    private static string? DecodeText(byte[] b, int n, out bool ok)
    {
        ok = false;
        if (n <= 0) return null;
        Encoding enc; int skip = 0;
        if (HasBom(b, n, out var e, out skip) && e != null) enc = e;
        else if (n >= 8 && LooksUtf16(b, n, out bool be)) enc = new UnicodeEncoding(be, false);
        else enc = new UTF8Encoding(false, false);
        if (enc is UnicodeEncoding && ((n - skip) & 1) != 0) n--;
        string s = enc.GetString(b, skip, n - skip);
        s = s.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\0", " ").Replace("\n", "\r\n");
        ok = true;
        return s;
    }

    // ---- UI updates ----
    private void CancelPending()
    {
        var c = _cts;
        _cts = null;
        if (c != null)
        {
            try { c.Cancel(); } catch (ObjectDisposedException) { }
            // do not dispose immediately: the worker may still be reading Token; GC handles it
        }
    }

    private void ResetViews()
    {
        _hex.SetStream(null);
        var old = _picture.Image;
        _picture.Image = null;
        old?.Dispose();
        _text.Text = "";
        _text.Visible = false;
        _picture.Visible = false;
        _loadingPanel.Visible = false;
        _message.Visible = true;
        _banner.Visible = false;
        _banner.Height = 0;
        _quality.Visible = false;
        _details.Items.Clear();
    }

    private void ShowMessage(string text)
    {
        _loadingPanel.Visible = false;
        _picture.Visible = false;
        _text.Visible = false;
        _message.Text = text;
        _message.Visible = true;
        _message.BringToFront();
    }

    private void ShowLoading()
    {
        _picture.Visible = false;
        _text.Visible = false;
        _message.Visible = false;
        _loadingPanel.Visible = true;
        _loadingPanel.BringToFront();
        CenterLoading();
    }

    private void ShowBanner(string text)
    {
        _banner.Text = text;
        var sz = TextRenderer.MeasureText(text, _banner.Font, new Size(Math.Max(100, ClientSize.Width - 20), 0), TextFormatFlags.WordBreak);
        _banner.Height = sz.Height + 12;
        _banner.Visible = true;
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (_banner.Visible && _banner.Text.Length > 0) ShowBanner(_banner.Text);
    }

    private void Apply(RecoveredItem item, LoadResult res)
    {
        _loadingPanel.Visible = false;
        if (res.Stream != null) _hex.SetStream(res.Stream);
        if (res.AllZero)
            ShowBanner("The data of this file reads as all zeros. It was most likely erased (TRIM on SSDs, or wiped). Recovery will produce an empty file.");

        if (res.Image != null)
        {
            _picture.Image = res.Image;
            _message.Visible = false;
            _text.Visible = false;
            _picture.Visible = true;
            _picture.BringToFront();
        }
        else if (res.Text != null)
        {
            _text.Text = res.Text;
            _message.Visible = false;
            _picture.Visible = false;
            _text.Visible = true;
            _text.BringToFront();
            _text.SelectionStart = 0;
        }
        else if (res.ImageFailed)
            ShowMessage("This image cannot be displayed — the data is probably damaged or overwritten. Check the Hex tab.");
        else if (res.Message != null)
            ShowMessage(res.Message);
        else if (res.AllZero)
            ShowMessage("No preview — the file contains only zeros.");
        else
        {
            string kind = DescribeType(item);
            string extra = ImageExts.Contains(item.Extension) && item.Size > MaxImageBytes ? "\r\nThis image is too large to preview here." : "";
            ShowMessage($"No preview available for this type of file.\r\n{kind}{extra}\r\n\r\nYou can still recover it, or inspect its bytes on the Hex tab.");
        }
    }

    private static string DescribeType(RecoveredItem item)
    {
        string cat = FileTypes.CategoryName(item.Category);
        string ext = item.Extension;
        return ext.Length > 0 ? $"Type: .{ext} file ({cat})" : $"Type: {cat}";
    }

    internal static string QualityMeaning(Recoverability q) => q switch
    {
        Recoverability.Good => "Good — the data looks intact and should recover normally.",
        Recoverability.Partial => "Partial — part of the file's space has been reused; expect damage or missing pieces.",
        Recoverability.Poor => "Poor — the data looks damaged or suspicious; the file may not open.",
        Recoverability.Overwritten => "Overwritten — the space is now used by other files; the result will most likely be garbage.",
        Recoverability.Zeroed => "Erased — the data reads as zeros (TRIM or wiped); nothing can be recovered.",
        Recoverability.NoData => "No data — no location of the file's data is known.",
        _ => "Not checked yet.",
    };

    private void ShowQuality(RecoveredItem item)
    {
        if (item.IsDirectory) return;
        _quality.Text = "Quality: " + QualityMeaning(item.Quality);
        _quality.BackColor = item.Quality switch
        {
            Recoverability.Good => Color.FromArgb(0xDC, 0xF2, 0xDC),
            Recoverability.Partial => Color.FromArgb(0xFF, 0xF0, 0xC8),
            Recoverability.Poor => Color.FromArgb(0xFF, 0xE0, 0xB2),
            Recoverability.Overwritten or Recoverability.Zeroed or Recoverability.NoData => Color.FromArgb(0xFF, 0xD0, 0xD0),
            _ => SystemColors.Control,
        };
        _quality.ForeColor = Color.Black;
        _quality.Visible = true;
    }

    private void FillDetails(IDiskReader? disk, RecoveredItem item, string? fullPath)
    {
        int sector = disk != null && disk.SectorSize > 0 ? disk.SectorSize : 512;
        string status = item.Source switch
        {
            FileSource.Carved => "Carved (found by file signature)",
            FileSource.NtfsOrphan => "Lost (old MFT record)",
            _ => item.IsDeleted ? "Deleted" : "Existing",
        };
        string F(DateTime? d) => d.HasValue ? d.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") : "unknown";
        long first = item.FirstDataOffset;
        var rows = new List<(string, string)>
        {
            ("Name", item.Name),
            ("Full path", fullPath ?? item.Name),
            ("Type", item.IsDirectory ? "Folder" : "File"),
            ("Size", $"{item.Size:N0} bytes ({Fmt.Size(item.Size)})"),
            ("Status", status),
            ("Quality", QualityMeaning(item.Quality)),
            ("Source", item.Source.ToString()),
            ("Created", F(item.Created)),
            ("Modified", F(item.Modified)),
            ("Category", FileTypes.CategoryName(item.Category)),
            ("Extension", item.Extension.Length > 0 ? "." + item.Extension : "none"),
            ("First data offset", first >= 0 ? $"0x{first:X} (LBA {first / sector:N0})" : "none"),
        };
        var runs = item.Runs ?? Array.Empty<DataRun>();
        var sb = new StringBuilder();
        sb.Append(runs.Length).Append(runs.Length == 1 ? " run" : " runs");
        rows.Add(("Data runs", sb.ToString()));
        for (int i = 0; i < runs.Length && i < 20; i++)
        {
            var r = runs[i];
            rows.Add(($"  Run {i + 1}", r.Sparse ? $"sparse +{r.Length:N0}" : $"0x{r.DeviceOffset:X} +{r.Length:N0}"));
        }
        if (runs.Length > 20) rows.Add(("  …", $"{runs.Length - 20:N0} more runs not shown"));
        rows.Add(("Resident", item.ResidentData != null ? $"yes ({item.ResidentData.Length:N0} bytes inside the record)" : "no"));
        rows.Add(("Compression", item.Compression == CompressionKind.Lznt1 ? "NTFS compression (LZNT1)" : "none"));
        rows.Add(("Note", string.IsNullOrEmpty(item.Note) ? "" : item.Note!));

        _details.BeginUpdate();
        _details.Items.Clear();
        foreach (var (k, v) in rows)
        {
            var li = new ListViewItem(k);
            li.SubItems.Add(v);
            _details.Items.Add(li);
        }
        _details.EndUpdate();
        FitDetailColumns();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            CancelPending();
            Interlocked.Increment(ref _callId);
            var img = _picture.Image;
            _picture.Image = null;
            img?.Dispose();
            _hex.SetStream(null);
        }
        base.Dispose(disposing);
    }
}
