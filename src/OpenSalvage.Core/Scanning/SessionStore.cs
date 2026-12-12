// M5 — persistent scan sessions (.ossession): GZip(Fastest) stream of a BinaryWriter. Format version 1.
using System.IO.Compression;
using System.Text;

namespace OpenSalvage.Core.Scanning;

public static class SessionStore
{
    public const string FileExtension = ".ossession";
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("OSSESS");
    private const ushort Version = 1;
    private const int MaxRuns = 5_000_000;
    private const int MaxBlob = 64 * 1024 * 1024;

    // ------------------------------------------------------------------------------------------------ save
    public static void Save(ScanSession session, string path, OperationStatus? status = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("No session file path given.", nameof(path));
        string tmp = path + ".tmp";
        var items = session.Snapshot();
        List<PartitionInfo> parts;
        lock (session.Partitions) parts = new List<PartitionInfo>(session.Partitions);
        long[] scanned;
        lock (session.ScannedVolumeOffsets) scanned = session.ScannedVolumeOffsets.ToArray();
        List<PendingMftRecord> pending;
        lock (session.PendingMftRecords) pending = new List<PendingMftRecord>(session.PendingMftRecords);

        if (status != null) status.SetPhase("Saving session", items.Count + pending.Count, "records");
        try
        {
            string? dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
            using (var gz = new GZipStream(fs, CompressionLevel.Fastest))
            using (var w = new BinaryWriter(gz, new UTF8Encoding(false)))
            {
                w.Write(Magic);
                w.Write(Version);
                WriteStr(w, session.SourcePath);
                WriteStr(w, session.SourceDescription);
                w.Write(session.SourceLength);
                w.Write(session.SectorSize);
                w.Write(session.QuickScanDone);
                w.Write(session.DeepScanDone);
                w.Write(session.DeepScanNextOffset);
                w.Write(session.DeepScanRangeStart);
                w.Write(session.DeepScanRangeEnd);
                w.Write(session.DeepScannedBytes);
                w.Write(session.ZeroBytes);
                long lastId = session.LastId;
                foreach (var it in items) if (it.Id > lastId) lastId = it.Id;
                w.Write(lastId);

                w.Write(parts.Count);
                foreach (var p in parts)
                {
                    w.Write(p.Index); w.Write(p.Offset); w.Write(p.Length);
                    WriteStr(w, p.Scheme); WriteStr(w, p.TypeName);
                    w.Write((int)p.FileSystem);
                    WriteNullable(w, p.Label);
                    w.Write(p.IsLost);
                }

                w.Write(scanned.Length);
                foreach (var o in scanned) w.Write(o);

                w.Write(pending.Count);
                long done = 0;
                foreach (var pm in pending)
                {
                    w.Write(pm.DeviceOffset);
                    WriteRecord(w, pm.Record);
                    if ((++done & 0x3FFF) == 0 && status != null) Interlocked.Exchange(ref status.Done, done);
                }

                w.Write(items.Count);
                foreach (var it in items)
                {
                    WriteItem(w, it);
                    if ((++done & 0x3FFF) == 0 && status != null) Interlocked.Exchange(ref status.Done, done);
                }
                w.Flush();
            }
            File.Move(tmp, path, overwrite: true);
            if (status != null) Interlocked.Exchange(ref status.Done, status.Total);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    private static void WriteStr(BinaryWriter w, string? s) => w.Write(s ?? "");

    private static void WriteNullable(BinaryWriter w, string? s)
    {
        w.Write(s != null);
        if (s != null) w.Write(s);
    }

    private static void WriteBlob(BinaryWriter w, byte[]? b)
    {
        if (b == null) { w.Write(-1); return; }
        w.Write(b.Length);
        w.Write(b);
    }

    private static void WriteRecord(BinaryWriter w, MftRecordInfo r)
    {
        w.Write(r.RecordNumber); w.Write(r.Sequence); w.Write(r.InUse); w.Write(r.IsDirectory);
        w.Write(r.BaseRecordRef);
        WriteNullable(w, r.Name);
        w.Write(r.ParentRef);
        w.Write(r.CreatedUtcTicks); w.Write(r.ModifiedUtcTicks);
        w.Write(r.DataSize); w.Write(r.ValidLength); w.Write(r.AllocatedSize);
        w.Write(r.HasData);
        WriteBlob(w, r.ResidentData);
        if (r.Runs == null) w.Write(-1);
        else
        {
            w.Write(r.Runs.Count);
            foreach (var (lcn, clusters) in r.Runs) { w.Write(lcn); w.Write(clusters); }
        }
        w.Write(r.DataStartVcn);
        w.Write(r.Compressed); w.Write(r.Encrypted); w.Write(r.Sparse);
        w.Write(r.CompressionUnitExponent);
        w.Write(r.HasAttributeList);
    }

    private static void WriteItem(BinaryWriter w, RecoveredItem it)
    {
        w.Write(it.Id); w.Write(it.ParentId);
        WriteStr(w, it.Name);
        w.Write(it.IsDirectory); w.Write(it.IsDeleted);
        w.Write(it.Size); w.Write(it.ValidLength);
        w.Write(it.CreatedUtcTicks); w.Write(it.ModifiedUtcTicks);
        w.Write((byte)it.Source); w.Write((byte)it.Quality); w.Write((byte)it.Category); w.Write((byte)it.Compression);
        w.Write(it.CompressionUnitBytes);
        var runs = it.Runs ?? Array.Empty<DataRun>();
        w.Write(runs.Length);
        foreach (var r in runs) { w.Write(r.DeviceOffset); w.Write(r.Length); w.Write(r.Sparse); }
        WriteBlob(w, it.ResidentData);
        WriteNullable(w, it.Note);
        w.Write(it.VolumeIndex);
        w.Write(it.Checked);
    }

    // ------------------------------------------------------------------------------------------------ load
    public static ScanSession Load(string path, OperationStatus? status = null)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("No session file path given.", nameof(path));
        if (status != null) status.SetPhase("Loading session", 0, "records");
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
            using var gz = new GZipStream(fs, CompressionMode.Decompress);
            using var r = new BinaryReader(gz, new UTF8Encoding(false));
            return ReadSession(r, status);
        }
        catch (EndOfStreamException)
        {
            throw new InvalidDataException("This session file is incomplete or damaged and cannot be loaded.");
        }
        catch (InvalidDataException ex) when (ex.Message.StartsWith("This ", StringComparison.Ordinal)) { throw; }
        catch (InvalidDataException ex)
        {
            // raw GZip/decoder message: not a session file or corrupt
            throw new InvalidDataException("This is not a valid OpenSalvage session file, or it is damaged and cannot be loaded.", ex);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or OverflowException or DecoderFallbackException or OutOfMemoryException)
        {
            throw new InvalidDataException("This session file is damaged and cannot be loaded.", ex);
        }
    }

    private static ScanSession ReadSession(BinaryReader r, OperationStatus? status)
    {
        byte[] magic;
        try { magic = r.ReadBytes(Magic.Length); }
        catch (InvalidDataException) { throw new InvalidDataException("This is not an OpenSalvage session file."); }
        if (magic.Length != Magic.Length || !magic.AsSpan().SequenceEqual(Magic))
            throw new InvalidDataException("This is not an OpenSalvage session file.");
        ushort ver = r.ReadUInt16();
        if (ver != Version)
            throw new InvalidDataException($"This session file was saved by a different version of OpenSalvage (format {ver}) and cannot be opened.");

        var s = new ScanSession
        {
            SourcePath = r.ReadString(),
            SourceDescription = r.ReadString(),
            SourceLength = r.ReadInt64(),
            SectorSize = r.ReadInt32(),
            QuickScanDone = r.ReadBoolean(),
            DeepScanDone = r.ReadBoolean(),
            DeepScanNextOffset = r.ReadInt64(),
            DeepScanRangeStart = r.ReadInt64(),
            DeepScanRangeEnd = r.ReadInt64(),
            DeepScannedBytes = r.ReadInt64(),
            ZeroBytes = r.ReadInt64(),
        };
        long lastId = r.ReadInt64();

        int n = ReadCount(r, "partitions");
        for (int i = 0; i < n; i++)
        {
            var p = new PartitionInfo
            {
                Index = r.ReadInt32(), Offset = r.ReadInt64(), Length = r.ReadInt64(),
                Scheme = r.ReadString(), TypeName = r.ReadString(),
                FileSystem = (FsType)r.ReadInt32(),
                Label = ReadNullable(r),
                IsLost = r.ReadBoolean(),
            };
            s.Partitions.Add(p);
        }

        n = ReadCount(r, "scanned volumes");
        for (int i = 0; i < n; i++) s.ScannedVolumeOffsets.Add(r.ReadInt64());

        int pendCount = ReadCount(r, "MFT records");
        long total = pendCount;
        long done = 0;
        for (int i = 0; i < pendCount; i++)
        {
            var pm = new PendingMftRecord { DeviceOffset = r.ReadInt64(), Record = ReadRecord(r) };
            s.PendingMftRecords.Add(pm);
            if ((++done & 0x3FFF) == 0 && status != null) Interlocked.Exchange(ref status.Done, done);
        }

        int itemCount = ReadCount(r, "items");
        if (status != null) { Interlocked.Exchange(ref status.Total, total + itemCount); }
        for (int i = 0; i < itemCount; i++)
        {
            s.Add(ReadItem(r));
            if ((++done & 0x3FFF) == 0 && status != null) Interlocked.Exchange(ref status.Done, done);
        }
        s.EnsureNextIdAtLeast(lastId);
        if (status != null) Interlocked.Exchange(ref status.Done, status.Total);
        return s;
    }

    private static int ReadCount(BinaryReader r, string what)
    {
        int n = r.ReadInt32();
        if (n < 0) throw new InvalidDataException($"This session file is damaged (bad {what} count).");
        return n;
    }

    private static string? ReadNullable(BinaryReader r) => r.ReadBoolean() ? r.ReadString() : null;

    private static byte[]? ReadBlob(BinaryReader r)
    {
        int len = r.ReadInt32();
        if (len == -1) return null;
        if (len < 0 || len > MaxBlob) throw new InvalidDataException("This session file is damaged (bad data block).");
        var b = r.ReadBytes(len);
        if (b.Length != len) throw new EndOfStreamException();
        return b;
    }

    private static MftRecordInfo ReadRecord(BinaryReader r)
    {
        var m = new MftRecordInfo
        {
            RecordNumber = r.ReadUInt32(), Sequence = r.ReadUInt16(), InUse = r.ReadBoolean(), IsDirectory = r.ReadBoolean(),
            BaseRecordRef = r.ReadUInt64(),
            Name = ReadNullable(r),
            ParentRef = r.ReadUInt64(),
            CreatedUtcTicks = r.ReadInt64(), ModifiedUtcTicks = r.ReadInt64(),
            DataSize = r.ReadInt64(), ValidLength = r.ReadInt64(), AllocatedSize = r.ReadInt64(),
            HasData = r.ReadBoolean(),
            ResidentData = ReadBlob(r),
        };
        int rc = r.ReadInt32();
        if (rc >= 0)
        {
            if (rc > MaxRuns) throw new InvalidDataException("This session file is damaged (bad run count).");
            var runs = new List<(long Lcn, long Clusters)>(Math.Min(rc, 4096));
            for (int i = 0; i < rc; i++) runs.Add((r.ReadInt64(), r.ReadInt64()));
            m.Runs = runs;
        }
        else if (rc != -1) throw new InvalidDataException("This session file is damaged (bad run count).");
        m.DataStartVcn = r.ReadInt64();
        m.Compressed = r.ReadBoolean(); m.Encrypted = r.ReadBoolean(); m.Sparse = r.ReadBoolean();
        m.CompressionUnitExponent = r.ReadInt32();
        m.HasAttributeList = r.ReadBoolean();
        return m;
    }

    private static RecoveredItem ReadItem(BinaryReader r)
    {
        var it = new RecoveredItem
        {
            Id = r.ReadInt64(), ParentId = r.ReadInt64(),
            Name = r.ReadString(),
            IsDirectory = r.ReadBoolean(), IsDeleted = r.ReadBoolean(),
            Size = r.ReadInt64(), ValidLength = r.ReadInt64(),
            CreatedUtcTicks = r.ReadInt64(), ModifiedUtcTicks = r.ReadInt64(),
            Source = (FileSource)r.ReadByte(), Quality = (Recoverability)r.ReadByte(),
            Category = (FileCategory)r.ReadByte(), Compression = (CompressionKind)r.ReadByte(),
            CompressionUnitBytes = r.ReadInt32(),
        };
        int rc = r.ReadInt32();
        if (rc < 0 || rc > MaxRuns) throw new InvalidDataException("This session file is damaged (bad run count).");
        if (rc > 0)
        {
            var runs = new DataRun[rc];
            for (int i = 0; i < rc; i++) runs[i] = new DataRun(r.ReadInt64(), r.ReadInt64(), r.ReadBoolean());
            it.Runs = runs;
        }
        it.ResidentData = ReadBlob(r);
        it.Note = ReadNullable(r);
        it.VolumeIndex = r.ReadInt32();
        it.Checked = r.ReadBoolean();
        return it;
    }
}
