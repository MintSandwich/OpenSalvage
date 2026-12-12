using OpenSalvage.Core.FileSystems.Ntfs;

namespace OpenSalvage.Core.Recovery;

/// <summary>Presents the data of a recovered item as a read-only, seekable stream.</summary>
public static class ItemReader
{
    public static Stream Open(IDiskReader disk, RecoveredItem item)
    {
        ArgumentNullException.ThrowIfNull(disk);
        ArgumentNullException.ThrowIfNull(item);
        return new RecoveryItemStream(disk, item);
    }

    public static byte[] ReadHead(IDiskReader disk, RecoveredItem item, int maxBytes)
    {
        ArgumentNullException.ThrowIfNull(disk);
        ArgumentNullException.ThrowIfNull(item);
        long want = Math.Min((long)Math.Max(0, maxBytes), Math.Max(0, item.Size));
        if (want <= 0) return Array.Empty<byte>();
        var buf = new byte[want];
        try
        {
            using var s = new RecoveryItemStream(disk, item);
            int got = 0;
            while (got < buf.Length)
            {
                int n = s.Read(buf, got, buf.Length - got);
                if (n <= 0) break;
                got += n;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not DeviceLostException)
        {
            // damaged data: whatever could not be read stays zero-filled
        }
        return buf;
    }

    private sealed class RecoveryItemStream : Stream
    {
        private const int DefaultUnit = 65536;
        private const int MaxUnit = 16 << 20;

        private readonly IDiskReader _disk;
        private readonly byte[]? _resident;
        private readonly DataRun[] _runs;
        private readonly long[] _starts;      // logical start of each run
        private readonly long _runsTotal;     // total logical length covered by runs
        private readonly long _length;
        private readonly long _validEnd;      // bytes at/after this read as zero
        private readonly bool _lznt1;
        private readonly int _unit;
        private long _pos;

        private byte[]? _unitBuf, _concatBuf;
        private long _unitIndex = -1;

        public RecoveryItemStream(IDiskReader disk, RecoveredItem item)
        {
            _disk = disk;
            _length = Math.Max(0, item.Size);
            _validEnd = item.ValidLength >= 0 ? Math.Min(item.ValidLength, _length) : _length;
            _resident = item.ResidentData;
            _runs = item.Runs ?? Array.Empty<DataRun>();
            _starts = new long[_runs.Length];
            long t = 0;
            for (int i = 0; i < _runs.Length; i++)
            {
                _starts[i] = t;
                long l = _runs[i].Length;
                if (l > 0) t = l > long.MaxValue - t ? long.MaxValue : t + l;
            }
            _runsTotal = t;
            _lznt1 = item.Compression == CompressionKind.Lznt1 && _resident == null;
            int u = item.CompressionUnitBytes;
            _unit = u <= 0 || u > MaxUnit ? DefaultUnit : u;
        }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => _length;
        public override long Position
        {
            get => _pos;
            set
            {
                ArgumentOutOfRangeException.ThrowIfNegative(value);
                _pos = value;
            }
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(ReadOnlySpan<byte> buffer) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin)
        {
            long np = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _pos + offset,
                SeekOrigin.End => _length + offset,
                _ => throw new ArgumentException("Invalid origin", nameof(origin)),
            };
            if (np < 0) throw new IOException("Attempted to seek before the beginning of the stream.");
            _pos = np;
            return np;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ArgumentNullException.ThrowIfNull(buffer);
            if (offset < 0 || count < 0 || offset > buffer.Length - count) throw new ArgumentOutOfRangeException(nameof(count));
            return Read(buffer.AsSpan(offset, count));
        }

        public override int Read(Span<byte> buffer)
        {
            if (buffer.IsEmpty || _pos >= _length) return 0;
            int n = (int)Math.Min(buffer.Length, _length - _pos);
            var dst = buffer[..n];
            long valid = Math.Clamp(_validEnd - _pos, 0, n);
            int vn = (int)valid;
            if (vn > 0)
            {
                if (_resident != null) ReadResident(_pos, dst[..vn]);
                else if (_lznt1) ReadCompressed(_pos, dst[..vn]);
                else ReadMapped(_pos, dst[..vn]);
            }
            if (vn < n) dst[vn..].Clear();
            _pos += n;
            return n;
        }

        private void ReadResident(long pos, Span<byte> dst)
        {
            var src = _resident!;
            dst.Clear();
            if (pos >= src.Length) return;
            int c = (int)Math.Min(dst.Length, src.Length - pos);
            src.AsSpan((int)pos, c).CopyTo(dst);
        }

        /// <summary>Index of the run containing logical position pos (pos &lt; _runsTotal); skips empty runs.</summary>
        private int FindRun(long pos)
        {
            int lo = 0, hi = _runs.Length - 1, ans = -1;
            while (lo <= hi)
            {
                int mid = (int)(((long)lo + hi) >> 1);
                if (_starts[mid] <= pos) { ans = mid; lo = mid + 1; } else hi = mid - 1;
            }
            // several runs may share a start when empty runs precede; the last one with start <= pos and Length > 0 wins
            while (ans > 0 && _runs[ans].Length <= 0) ans--;
            return ans;
        }

        private void ReadDevice(in DataRun run, long offsetInRun, Span<byte> dst)
        {
            if (run.Sparse || run.DeviceOffset < 0 || offsetInRun > long.MaxValue - run.DeviceOffset) { dst.Clear(); return; }
            int got = _disk.Read(run.DeviceOffset + offsetInRun, dst);
            if (got < 0) got = 0;
            if (got < dst.Length) dst[got..].Clear();
        }

        /// <summary>Plain (uncompressed) mapping of logical bytes through the run list. Zero beyond the runs.</summary>
        private void ReadMapped(long pos, Span<byte> dst)
        {
            int done = 0;
            while (done < dst.Length)
            {
                long p = pos + done;
                if (p >= _runsTotal) { dst[done..].Clear(); return; }
                int i = FindRun(p);
                if (i < 0 || _runs[i].Length <= 0) { dst[done..].Clear(); return; }
                long inRun = p - _starts[i];
                int take = (int)Math.Min(dst.Length - done, _runs[i].Length - inRun);
                if (take <= 0) { dst[done..].Clear(); return; }
                ReadDevice(_runs[i], inRun, dst.Slice(done, take));
                done += take;
            }
        }

        private void ReadCompressed(long pos, Span<byte> dst)
        {
            int done = 0;
            while (done < dst.Length)
            {
                long p = pos + done;
                long k = p / _unit;
                var buf = GetUnit(k);
                int inUnit = (int)(p - k * _unit);
                int take = Math.Min(dst.Length - done, _unit - inUnit);
                buf.AsSpan(inUnit, take).CopyTo(dst.Slice(done, take));
                done += take;
            }
        }

        private byte[] GetUnit(long k)
        {
            _unitBuf ??= new byte[_unit];
            if (_unitIndex == k) return _unitBuf;
            _unitIndex = -1;
            var outBuf = _unitBuf;
            Array.Clear(outBuf);
            long start = k * _unit;
            long end = Math.Min(start + _unit, _runsTotal);
            if (start >= end) { _unitIndex = k; return outBuf; }

            _concatBuf ??= new byte[_unit];
            int concat = 0;
            bool sparse = false;
            long p = start;
            while (p < end)
            {
                int i = FindRun(p);
                if (i < 0 || _runs[i].Length <= 0) break;
                long inRun = p - _starts[i];
                int take = (int)Math.Min(end - p, _runs[i].Length - inRun);
                if (take <= 0) break;
                if (_runs[i].Sparse) sparse = true;
                else
                {
                    ReadDevice(_runs[i], inRun, _concatBuf.AsSpan(concat, take));
                    concat += take;
                }
                p += take;
            }

            if (concat == 0) { /* all sparse (or nothing mapped) */ }
            else if (!sparse)
            {
                _concatBuf.AsSpan(0, concat).CopyTo(outBuf);       // stored raw
            }
            else
            {
                try { Lznt1.Decompress(_concatBuf.AsSpan(0, concat), outBuf); }
                catch (Exception ex) when (ex is not OperationCanceledException && ex is not DeviceLostException)
                {
                    // undecodable unit: whatever was produced (if anything) stays, the rest is zero
                }
            }
            _unitIndex = k;
            return outBuf;
        }
    }
}
