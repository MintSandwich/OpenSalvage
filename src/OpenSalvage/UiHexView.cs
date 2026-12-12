// M8 — owner-drawn virtual hex viewer over a seekable read-only stream.
using System.ComponentModel;
using OpenSalvage.Core;

namespace OpenSalvage;

/// <summary>Virtual hex viewer: offset | 16 hex bytes | ASCII. Pages of 64 KiB are loaded on demand on a worker thread.
/// The view owns the stream it is given and disposes it when replaced or disposed.</summary>
public sealed class UiHexView : Control
{
    private const int BytesPerLine = 16;
    private const int PageSize = 64 * 1024;
    private const int MaxCachedPages = 24;
    private const int ProportionalRange = 1 << 30;

    private readonly VScrollBar _bar = new() { Dock = DockStyle.Right, SmallChange = 1 };
    private readonly object _streamLock = new();   // guards caches + stream reference (never held during I/O)
    private readonly object _ioLock = new();       // serialises reads on the stream
    private readonly Dictionary<long, byte[]?> _pages = new();   // null value = read failed
    private readonly Queue<long> _pageOrder = new();
    private readonly HashSet<long> _loading = new();
    private Stream? _stream;
    private long _length;
    private long _totalLines;
    private long _topLine;
    private int _generation;
    private int _lineHeight = 16, _charWidth = 8, _visibleLines = 1;
    private bool _updatingBar;
    private bool _disposedFlag;
    private Font _font;
    private int _offsetDigits = 8;

    public UiHexView()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.ResizeRedraw | ControlStyles.Selectable | ControlStyles.Opaque, true);
        TabStop = true;
        DoubleBuffered = true;
        _font = new Font("Consolas", 10f, FontStyle.Regular, GraphicsUnit.Point);
        Font = _font;
        BackColor = SystemColors.Window;
        ForeColor = SystemColors.WindowText;
        _bar.Scroll += (_, _) => OnBarChanged();
        _bar.ValueChanged += (_, _) => OnBarChanged();
        Controls.Add(_bar);
        MeasureFont();
    }

    [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public long Length => _length;

    /// <summary>Replaces the displayed stream (null clears). The view takes ownership of the stream.</summary>
    public void SetStream(Stream? stream)
    {
        Stream? old;
        lock (_streamLock)
        {
            old = _stream;
            _stream = null;
            Interlocked.Increment(ref _generation);
            _pages.Clear(); _pageOrder.Clear(); _loading.Clear();
            long len = 0;
            if (stream != null)
            {
                try { len = stream.CanSeek ? Math.Max(0, stream.Length) : 0; } catch { len = 0; }
                if (len > 0 && stream.CanRead && stream.CanSeek) _stream = stream;
                else { try { stream.Dispose(); } catch { } }
            }
            _length = len;
        }
        if (old != null) { try { old.Dispose(); } catch { } }
        _totalLines = (_length + BytesPerLine - 1) / BytesPerLine;
        _offsetDigits = _length > 0xFFFFFFFFL ? 12 : 8;
        _topLine = 0;
        UpdateBar();
        Invalidate();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposedFlag)
        {
            _disposedFlag = true;
            Stream? old;
            lock (_streamLock) { old = _stream; _stream = null; Interlocked.Increment(ref _generation); _pages.Clear(); _loading.Clear(); _pageOrder.Clear(); }
            if (old != null) { try { old.Dispose(); } catch { } }
            _font.Dispose();
        }
        base.Dispose(disposing);
    }

    protected override void OnFontChanged(EventArgs e) { base.OnFontChanged(e); MeasureFont(); UpdateBar(); Invalidate(); }
    protected override void OnSizeChanged(EventArgs e) { base.OnSizeChanged(e); UpdateBar(); }
    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); Focus(); }

    private void MeasureFont()
    {
        var f = Font;
        var flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
        var sz = TextRenderer.MeasureText("0000000000000000000000000000000000000000", f, new Size(int.MaxValue, int.MaxValue), flags);
        _charWidth = Math.Max(1, (int)Math.Round(sz.Width / 40.0));
        _lineHeight = Math.Max(8, f.Height + 2);
    }

    private int VisibleLines => Math.Max(1, ClientSize.Height / _lineHeight);

    private long MaxTop => Math.Max(0, _totalLines - VisibleLines);

    private bool Proportional => MaxTop > ProportionalRange;

    private void UpdateBar()
    {
        _visibleLines = VisibleLines;
        _updatingBar = true;
        try
        {
            long maxTop = MaxTop;
            if (_topLine > maxTop) _topLine = maxTop;
            if (maxTop <= 0) { _bar.Enabled = false; _bar.Minimum = 0; _bar.Maximum = 0; _bar.Value = 0; return; }
            _bar.Enabled = true;
            _bar.Minimum = 0;
            if (!Proportional)
            {
                int large = Math.Max(1, Math.Min(_visibleLines, ProportionalRange / 2));
                _bar.LargeChange = large;
                _bar.Maximum = (int)Math.Min(int.MaxValue - 1, maxTop + large - 1);
                _bar.Value = (int)Math.Min(_topLine, maxTop);
            }
            else
            {
                _bar.LargeChange = 1 << 20;
                _bar.Maximum = ProportionalRange + _bar.LargeChange - 1;
                double frac = (double)_topLine / maxTop;
                _bar.Value = (int)Math.Clamp(frac * ProportionalRange, 0, ProportionalRange);
            }
        }
        catch (ArgumentException) { }
        finally { _updatingBar = false; }
    }

    private void OnBarChanged()
    {
        if (_updatingBar) return;
        long maxTop = MaxTop;
        if (maxTop <= 0) return;
        long top;
        if (!Proportional) top = _bar.Value;
        else
        {
            top = _bar.Value >= ProportionalRange ? maxTop : (long)((double)_bar.Value / ProportionalRange * maxTop);
        }
        SetTop(top, false);
    }

    private void SetTop(long top, bool updateBar = true)
    {
        top = Math.Clamp(top, 0, MaxTop);
        if (top == _topLine) return;
        _topLine = top;
        if (updateBar) UpdateBar();
        Invalidate();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        int notches = e.Delta / 120;
        if (notches == 0) notches = e.Delta > 0 ? 1 : -1;
        long step = (long)notches * 3;
        if (Proportional) step *= Math.Max(1, MaxTop / 100000);
        SetTop(_topLine - step);
    }

    protected override bool IsInputKey(Keys keyData)
    {
        switch (keyData & Keys.KeyCode)
        {
            case Keys.Up: case Keys.Down: case Keys.PageUp: case Keys.PageDown: case Keys.Home: case Keys.End: return true;
        }
        return base.IsInputKey(keyData);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        long page = Math.Max(1, VisibleLines - 1);
        switch (e.KeyCode)
        {
            case Keys.Up: SetTop(_topLine - 1); e.Handled = true; break;
            case Keys.Down: SetTop(_topLine + 1); e.Handled = true; break;
            case Keys.PageUp: SetTop(_topLine - page); e.Handled = true; break;
            case Keys.PageDown: SetTop(_topLine + page); e.Handled = true; break;
            case Keys.Home: SetTop(0); e.Handled = true; break;
            case Keys.End: SetTop(MaxTop); e.Handled = true; break;
        }
    }

    // ---- page cache ----
    private bool TryGetPage(long pageIndex, out byte[]? data, out bool known)
    {
        lock (_streamLock)
        {
            if (_pages.TryGetValue(pageIndex, out data)) { known = true; return true; }
            known = false;
            if (_stream != null && _loading.Add(pageIndex))
            {
                int gen = _generation;
                _ = Task.Run(() => LoadPage(pageIndex, gen));
            }
            return false;
        }
    }

    private void LoadPage(long pageIndex, int gen)
    {
        byte[]? buf = null;
        try
        {
            Stream? stream; long length;
            lock (_streamLock)
            {
                if (gen != _generation || _stream == null) return;
                stream = _stream; length = _length;
            }
            lock (_ioLock)
            {
                long pos = pageIndex * PageSize;
                long want = Math.Min(PageSize, length - pos);
                if (want > 0)
                {
                    var tmp = new byte[want];
                    stream.Seek(pos, SeekOrigin.Begin);
                    int got = 0;
                    while (got < want)
                    {
                        int n = stream.Read(tmp, got, (int)want - got);
                        if (n <= 0) break;
                        got += n;
                    }
                    buf = got == want ? tmp : null;       // short read of a fixed-length stream = error
                    if (got > 0 && got < want) { Array.Clear(tmp, got, (int)want - got); buf = tmp; }
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (DeviceLostException) { buf = null; }
        catch { buf = null; }

        lock (_streamLock)
        {
            if (gen != _generation) return;
            _loading.Remove(pageIndex);
            _pages[pageIndex] = buf;
            _pageOrder.Enqueue(pageIndex);
            while (_pageOrder.Count > MaxCachedPages) _pages.Remove(_pageOrder.Dequeue());
        }
        try { if (!IsDisposed && IsHandleCreated) BeginInvoke(new Action(() => { if (!IsDisposed) Invalidate(); })); }
        catch (InvalidOperationException) { }
    }

    // ---- painting ----
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        int avail = ClientSize.Width - _bar.Width;
        var flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.Left | TextFormatFlags.NoClipping;
        if (_length <= 0)
        {
            TextRenderer.DrawText(g, "(no data)", Font, new Point(6, 4), SystemColors.GrayText, flags);
            return;
        }
        int lines = Math.Min(_visibleLines + 1, (int)Math.Min(int.MaxValue, _totalLines - _topLine));
        int x0 = 4;
        int hexX = x0 + (_offsetDigits + 2) * _charWidth;
        int asciiX = hexX + (BytesPerLine * 3 + 2) * _charWidth;
        // column separators
        using (var pen = new Pen(SystemColors.ControlLight))
        {
            g.DrawLine(pen, hexX - _charWidth, 0, hexX - _charWidth, ClientSize.Height);
            g.DrawLine(pen, asciiX - _charWidth, 0, asciiX - _charWidth, ClientSize.Height);
        }
        Color addr = Color.FromArgb(0x60, 0x60, 0x90);
        var sbHex = new char[BytesPerLine * 3 + 2];
        var sbAsc = new char[BytesPerLine];
        var sbOff = new char[_offsetDigits];
        const string HexDigits = "0123456789ABCDEF";
        for (int i = 0; i < lines; i++)
        {
            long line = _topLine + i;
            long off = line * BytesPerLine;
            if (off >= _length) break;
            int y = i * _lineHeight + 1;
            if (y > e.ClipRectangle.Bottom || y + _lineHeight < e.ClipRectangle.Top) continue;
            long pageIdx = off / PageSize;
            TryGetPage(pageIdx, out var page, out bool known);
            int inPage = (int)(off - pageIdx * PageSize);
            for (int k = 0; k < sbOff.Length; k++) sbOff[sbOff.Length - 1 - k] = HexDigits[(int)((off >> (4 * k)) & 0xF)];
            int pos = 0;
            for (int b = 0; b < BytesPerLine; b++)
            {
                long abs = off + b;
                if (abs >= _length) { sbHex[pos++] = ' '; sbHex[pos++] = ' '; sbHex[pos++] = ' '; sbAsc[b] = ' '; }
                else if (!known) { sbHex[pos++] = '.'; sbHex[pos++] = '.'; sbHex[pos++] = ' '; sbAsc[b] = ' '; }
                else if (page == null || inPage + b >= page.Length) { sbHex[pos++] = '?'; sbHex[pos++] = '?'; sbHex[pos++] = ' '; sbAsc[b] = '?'; }
                else
                {
                    byte v = page[inPage + b];
                    sbHex[pos++] = HexDigits[v >> 4]; sbHex[pos++] = HexDigits[v & 0xF]; sbHex[pos++] = ' ';
                    sbAsc[b] = v >= 0x20 && v < 0x7F ? (char)v : '.';
                }
                if (b == 7) sbHex[pos++] = ' ';
            }
            TextRenderer.DrawText(g, new string(sbOff), Font, new Point(x0, y), addr, flags);
            TextRenderer.DrawText(g, new string(sbHex, 0, pos), Font, new Point(hexX, y), ForeColor, flags);
            TextRenderer.DrawText(g, new string(sbAsc), Font, new Point(asciiX, y), Color.FromArgb(0x30, 0x70, 0x30), flags);
        }
        if (avail < 0) return;
    }
}
