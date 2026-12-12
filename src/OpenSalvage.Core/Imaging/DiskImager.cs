// Copies a source device range into a raw image file (resumable, read-ahead, bad-sector log). The source is only read.
using System.Globalization;
using System.Text;
using OpenSalvage.Core.IO;

namespace OpenSalvage.Core.Imaging;

public static class DiskImager
{
    const int ChunkSize = 4 * 1024 * 1024;
    const long ResumeAlign = 1L << 20;

    public static void CreateImage(IDiskReader source, string destinationPath, long start, long length, bool resume,
                                   OperationControl ctl, OperationStatus status)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(ctl);
        ArgumentNullException.ThrowIfNull(status);
        if (string.IsNullOrWhiteSpace(destinationPath)) throw new ArgumentException("Destination path is empty.", nameof(destinationPath));
        if (start < 0) throw new ArgumentOutOfRangeException(nameof(start));
        if (start >= source.Length) throw new ArgumentOutOfRangeException(nameof(start), "Start is beyond the end of the source.");
        long maxLen = source.Length - start;
        if (length <= 0 || length > maxLen) length = maxLen;

        string dest = Path.GetFullPath(destinationPath);
        if (dest.StartsWith(@"\\.\", StringComparison.Ordinal))
            throw new ArgumentException("The destination must be a file, not a device.", nameof(destinationPath));
        if (!source.IsDevice && string.Equals(dest, Path.GetFullPath(source.Path), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The image file must not overwrite the source image.");
        if (DeviceGuard.IsSameDisk(dest, source.Path))
            throw new InvalidOperationException("The image file must not be on the disk you are recovering from.");

        string? dir = Path.GetDirectoryName(dest);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        long resumeAt = 0;
        if (resume && File.Exists(dest))
        {
            long existing = new FileInfo(dest).Length;
            resumeAt = Math.Min(existing / ResumeAlign * ResumeAlign, length);
        }

        // free space check
        long remaining = length - resumeAt;
        try
        {
            string? root = Path.GetPathRoot(dest);
            if (!string.IsNullOrEmpty(root) && !root.StartsWith(@"\\", StringComparison.Ordinal))
            {
                long free = new DriveInfo(root).AvailableFreeSpace;
                // an existing file is truncated/overwritten, so its (to be freed) bytes count as available
                if (File.Exists(dest)) free += Math.Max(0, new FileInfo(dest).Length - resumeAt);
                if (free < remaining)
                    throw new IOException($"Not enough free space on {root}: the image needs {Fmt.Size(remaining)} but only {Fmt.Size(free)} is available.");
            }
        }
        catch (Exception ex) when (ex is ArgumentException or UnauthorizedAccessException or InvalidOperationException) { }

        long badBaseline = source.BadSectorCount;
        status.SetPhase("Creating disk image", length);
        status.Unit = "bytes";
        if (resumeAt > 0) Interlocked.Add(ref status.Done, resumeAt);

        using var fs = new FileStream(dest, resume && File.Exists(dest) ? FileMode.OpenOrCreate : FileMode.Create,
            FileAccess.Write, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        if (resumeAt > 0 || fs.Length > 0) fs.SetLength(resumeAt);
        fs.Position = resumeAt;

        long pos = resumeAt;          // bytes of the span completed (written)
        Task<int>? pending = null;
        try
        {
            var bufA = new byte[ChunkSize];
            var bufB = new byte[ChunkSize];
            byte[] cur = bufA, nxt = bufB;
            int curLen = 0;

            if (pos < length)
            {
                ctl.Checkpoint();
                curLen = ReadChunk(source, start + pos, cur, (int)Math.Min(ChunkSize, length - pos));
            }
            while (pos < length)
            {
                long afterCur = pos + curLen;
                if (afterCur < length)
                {
                    var nb = nxt;
                    long nOff = start + afterCur;
                    int nLen = (int)Math.Min(ChunkSize, length - afterCur);
                    pending = Task.Run(() => ReadChunk(source, nOff, nb, nLen));
                }
                fs.Write(cur, 0, curLen);
                pos += curLen;
                Interlocked.Add(ref status.Done, curLen);
                Interlocked.Exchange(ref status.CurrentOffset, start + pos);
                Interlocked.Exchange(ref status.BadSectors, source.BadSectorCount - badBaseline);

                if (pos >= length) break;
                curLen = pending!.GetAwaiter().GetResult();
                pending = null;
                (cur, nxt) = (nxt, cur);
                ctl.Checkpoint();
            }
            fs.Flush(true);
        }
        finally
        {
            if (pending != null)
            {
                try { pending.GetAwaiter().GetResult(); } catch { /* read-ahead result is discarded */ }
            }
            try { fs.Flush(true); } catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
            try { WriteBadSectorLog(source, dest, start, resumeAt, pos, resume); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { status.AddLog("Could not write the bad sector list: " + ex.Message); }
            Interlocked.Exchange(ref status.BadSectors, source.BadSectorCount - badBaseline);
        }
        status.AddLog($"Image created: {dest} ({Fmt.Size(length)})");
    }

    static int ReadChunk(IDiskReader source, long offset, byte[] buf, int len)
    {
        int got = source.Read(offset, buf.AsSpan(0, len));
        if (got < len) buf.AsSpan(Math.Max(got, 0), len - Math.Max(got, 0)).Clear();
        return len;
    }

    static void WriteBadSectorLog(IDiskReader source, string dest, long start, long resumeAt, long pos, bool resume)
    {
        if (source is not DiskReader dr) return;
        string path = dest + ".badsectors.txt";
        long from = start + resumeAt, to = start + pos;
        var lines = new List<string>();

        if (resume && resumeAt > 0 && File.Exists(path))
        {
            foreach (string line in File.ReadLines(path))
            {
                var t = line.Trim();
                if (t.Length == 0 || t[0] == '#') continue;
                var parts = t.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 3 && TryHex(parts[0], out long img) && img < resumeAt) lines.Add(t);
            }
        }
        foreach (var (off, len) in dr.BadRanges)
        {
            long s = Math.Max(off, from), e = Math.Min(off + len, to);
            if (e <= s) continue;
            lines.Add($"0x{s - start:X} 0x{e - s:X} 0x{s:X}");
        }
        if (lines.Count == 0) { if (resumeAt == 0 && File.Exists(path)) File.Delete(path); return; }
        var sb = new StringBuilder();
        sb.AppendLine("# OpenSalvage unreadable ranges (zero-filled in the image). Columns: image offset, length, source device offset (hex bytes)");
        foreach (var l in lines) sb.AppendLine(l);
        File.WriteAllText(path, sb.ToString());
    }

    static bool TryHex(string s, out long v)
    {
        v = 0;
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        return long.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out v);
    }
}
