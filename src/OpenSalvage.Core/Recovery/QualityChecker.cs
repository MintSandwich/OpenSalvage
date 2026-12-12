namespace OpenSalvage.Core.Recovery;

/// <summary>Cheap recoverability heuristics: is the data location known, is it all zeros, does the header match the extension.</summary>
public static class QualityChecker
{
    private const int HeadBytes = 64 * 1024;

    public static Recoverability Check(IDiskReader disk, RecoveredItem item)
    {
        ArgumentNullException.ThrowIfNull(disk);
        ArgumentNullException.ThrowIfNull(item);
        if (item.IsDirectory) return item.Quality;
        if (item.Size <= 0) return Recoverability.Good;
        if (item.ResidentData == null && (item.Runs == null || item.Runs.Length == 0)) return Recoverability.NoData;

        var head = ItemReader.ReadHead(disk, item, HeadBytes);
        if (head.AsSpan().IndexOfAnyExcept((byte)0) < 0) return Recoverability.Zeroed;
        if (!SignatureMatches(item.Extension, head)) return Recoverability.Poor;
        return item.Quality == Recoverability.Unknown ? Recoverability.Good : item.Quality;
    }

    public static void CheckMany(IDiskReader disk, IReadOnlyList<RecoveredItem> items, OperationControl ctl, OperationStatus status)
    {
        ArgumentNullException.ThrowIfNull(disk);
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(ctl);
        ArgumentNullException.ThrowIfNull(status);
        status.SetPhase("Checking recoverability", items.Count, "files");
        Interlocked.Exchange(ref status.ItemsTotal, items.Count);
        Interlocked.Exchange(ref status.ItemsDone, 0);
        for (int i = 0; i < items.Count; i++)
        {
            ctl.Checkpoint();
            var it = items[i];
            status.Detail = it.Name;
            try { it.Quality = Check(disk, it); }
            catch (Exception ex) when (ex is not OperationCanceledException && ex is not DeviceLostException)
            {
                Interlocked.Increment(ref status.Errors);
            }
            Interlocked.Increment(ref status.Done);
            Interlocked.Increment(ref status.ItemsDone);
        }
    }

    private static bool At(ReadOnlySpan<byte> h, int off, ReadOnlySpan<byte> sig) =>
        h.Length >= off + sig.Length && h.Slice(off, sig.Length).SequenceEqual(sig);

    private static bool Ascii(ReadOnlySpan<byte> h, int off, string s)
    {
        if (h.Length < off + s.Length) return false;
        for (int i = 0; i < s.Length; i++) if (h[off + i] != (byte)s[i]) return false;
        return true;
    }

    /// <summary>True when the extension has no known signature or the head matches it.</summary>
    internal static bool SignatureMatches(string ext, ReadOnlySpan<byte> h)
    {
        switch (ext)
        {
            case "jpg": case "jpeg": return At(h, 0, new byte[] { 0xFF, 0xD8, 0xFF });
            case "png": return At(h, 0, new byte[] { 0x89, 0x50, 0x4E, 0x47 });
            case "gif": return Ascii(h, 0, "GIF8");
            case "bmp": return Ascii(h, 0, "BM");
            case "tif": case "tiff": return At(h, 0, new byte[] { 0x49, 0x49, 0x2A, 0x00 }) || At(h, 0, new byte[] { 0x4D, 0x4D, 0x00, 0x2A });
            case "pdf": return Ascii(h, 0, "%PDF");
            case "zip": case "docx": case "xlsx": case "pptx": case "odt": case "ods": case "odp": case "epub": case "jar": case "apk":
                return At(h, 0, new byte[] { 0x50, 0x4B, 0x03, 0x04 });
            case "doc": case "xls": case "ppt": case "msg": case "msi": return At(h, 0, new byte[] { 0xD0, 0xCF, 0x11, 0xE0 });
            case "rar": return Ascii(h, 0, "Rar!");
            case "7z": return At(h, 0, new byte[] { 0x37, 0x7A, 0xBC, 0xAF });
            case "gz": return At(h, 0, new byte[] { 0x1F, 0x8B });
            case "exe": case "dll": case "sys": return Ascii(h, 0, "MZ");
            case "mp3": return Ascii(h, 0, "ID3") || (h.Length >= 2 && h[0] == 0xFF && (h[1] & 0xE0) == 0xE0);
            case "wav": case "avi": return Ascii(h, 0, "RIFF");
            case "mp4": case "mov": case "m4a": case "3gp":
                return Ascii(h, 4, "ftyp") || Ascii(h, 4, "moov") || Ascii(h, 4, "mdat") || Ascii(h, 4, "wide") || Ascii(h, 4, "free");
            case "mkv": case "webm": return At(h, 0, new byte[] { 0x1A, 0x45, 0xDF, 0xA3 });
            case "flac": return Ascii(h, 0, "fLaC");
            case "ogg": return Ascii(h, 0, "OggS");
            case "sqlite": return Ascii(h, 0, "SQLite format 3");
            case "psd": return Ascii(h, 0, "8BPS");
            case "rtf": return Ascii(h, 0, "{" + (char)92 + "rtf");
            case "wmv": case "wma": return At(h, 0, new byte[] { 0x30, 0x26, 0xB2, 0x75 });
            default: return true;
        }
    }
}
