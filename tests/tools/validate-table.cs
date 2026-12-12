// Independent GPT/MBR validator (own implementation of the UEFI 2.x GPT and classic MBR rules; shares no code with the app).
// Usage: dotnet run validate-table.cs -- <image> [--expect-gpt|--expect-mbr] [--expect-count N]
//        [--expect-entry <startBytes>:<minLengthBytes>:<basic|efi|recovery|0xNN>]...
// Reads a raw image or a fixed VHD (last 512 bytes start with "conectix": data length = file length - 512). Sector size 512.
using System.Text;

if (args.Length < 1) { Console.Error.WriteLine("usage: validate-table <image> [options]"); return 2; }
string path = args[0];
bool expGpt = false, expMbr = false; int expCount = -1;
var expEntries = new List<(long start, long minLen, string type)>();
for (int i = 1; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--expect-gpt": expGpt = true; break;
        case "--expect-mbr": expMbr = true; break;
        case "--expect-count": expCount = int.Parse(args[++i]); break;
        case "--expect-entry":
            var p = args[++i].Split(':');
            expEntries.Add((long.Parse(p[0]), long.Parse(p[1]), p[2].ToLowerInvariant())); break;
        default: Console.Error.WriteLine("unknown option " + args[i]); return 2;
    }
}

var errors = new List<string>();
void Err(string m) => errors.Add(m);

const int S = 512;
using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
long fileLen = fs.Length, L = fileLen;
bool vhd = false;
if (fileLen >= 512)
{
    var tail = ReadAt(fileLen - 512, 512);
    if (Encoding.ASCII.GetString(tail, 0, 8) == "conectix") { vhd = true; L = fileLen - 512; }
}
if (L % S != 0) { Err($"data length {L} is not a multiple of {S}"); }
long N = L / S;
Console.WriteLine($"Image: {path}  fileLength={fileLen}  dataLength={L}{(vhd ? " (fixed VHD footer excluded)" : "")}  sectors N={N}");

byte[] ReadAt(long off, int len)
{
    var b = new byte[len]; fs.Seek(off, SeekOrigin.Begin);
    int got = 0; while (got < len) { int r = fs.Read(b, got, len - got); if (r <= 0) break; got += r; }
    return b;
}
byte[] Lba(long lba, int count = 1) => ReadAt(lba * S, count * S);

var crcTable = new uint[256];
for (uint n = 0; n < 256; n++) { uint c = n; for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1; crcTable[n] = c; }
uint Crc(byte[] d, int off, int len) { uint c = 0xFFFFFFFF; for (int i = 0; i < len; i++) c = crcTable[(c ^ d[off + i]) & 0xFF] ^ (c >> 8); return ~c; }

string kind = "none";
var parts = new List<(long start, long end, string typeDesc, string typeKey, string name)>();   // end exclusive (bytes)

var mbr = Lba(0);
bool sig = mbr[510] == 0x55 && mbr[511] == 0xAA;
if (!sig) Err("LBA 0 lacks the 0x55AA signature");
int[] mtypes = new int[4];
bool isProtective = sig && mbr[446 + 4] == 0xEE;

if (sig && isProtective)
{
    kind = "gpt";
    // protective MBR
    for (int r = 0; r < 4; r++) mtypes[r] = mbr[446 + 16 * r + 4];
    if (mtypes[0] != 0xEE) Err("protective MBR record 1 type is not 0xEE");
    for (int r = 1; r < 4; r++) if (mbr.AsSpan(446 + 16 * r, 16).ToArray().Any(x => x != 0)) Err($"protective MBR record {r + 1} is not empty");
    if (mbr[446] != 0x00) Err("protective MBR boot flag is not 0");
    if (!(mbr[447] == 0x00 && mbr[448] == 0x02 && mbr[449] == 0x00)) Err($"protective MBR start CHS is {mbr[447]:X2} {mbr[448]:X2} {mbr[449]:X2}, expected 00 02 00");
    uint pStart = BitConverter.ToUInt32(mbr, 446 + 8), pSize = BitConverter.ToUInt32(mbr, 446 + 12);
    if (pStart != 1) Err($"protective MBR StartingLBA = {pStart}, expected 1");
    uint wantSize = (uint)Math.Min(N - 1, 0xFFFFFFFFL);
    if (pSize != wantSize) Err($"protective MBR SizeInLBA = {pSize}, expected {wantSize}");
    if (mbr.AsSpan(0, 446).ToArray().Any(x => x != 0)) Err("protective MBR bytes 0..445 are not all zero");
    if (mbr[451] != 0xFF || mbr[452] != 0xFF || mbr[453] != 0xFF) Err("protective MBR end CHS is not FF FF FF");

    Guid diskGuidP = Guid.Empty, diskGuidB = Guid.Empty;
    byte[]? arrP = null, arrB = null;
    bool hdrOk(long lba, bool primary, out Guid dg, out byte[]? arr)
    {
        dg = Guid.Empty; arr = null;
        string nm = primary ? "primary" : "backup";
        if (lba < 1 || lba >= N) { Err($"{nm} header LBA {lba} outside disk"); return false; }
        var h = Lba(lba);
        bool ok = true;
        if (Encoding.ASCII.GetString(h, 0, 8) != "EFI PART") { Err($"{nm} header: bad signature"); return false; }
        if (BitConverter.ToUInt32(h, 8) != 0x00010000) { Err($"{nm} header: revision {BitConverter.ToUInt32(h, 8):X8}, expected 00010000"); ok = false; }
        uint hs = BitConverter.ToUInt32(h, 12);
        if (hs != 92) { Err($"{nm} header: size {hs}, expected 92"); ok = false; }
        uint hcrc = BitConverter.ToUInt32(h, 16);
        if (hs >= 92 && hs <= S)
        {
            var c = (byte[])h.Clone(); c[16] = c[17] = c[18] = c[19] = 0;
            uint calc = Crc(c, 0, (int)hs);
            if (calc != hcrc) { Err($"{nm} header: CRC32 stored {hcrc:X8} but computed {calc:X8}"); ok = false; }
        }
        if (BitConverter.ToUInt32(h, 20) != 0) { Err($"{nm} header: reserved field non-zero"); ok = false; }
        long my = BitConverter.ToInt64(h, 24), alt = BitConverter.ToInt64(h, 32);
        long wantMy = primary ? 1 : N - 1, wantAlt = primary ? N - 1 : 1;
        if (my != wantMy) { Err($"{nm} header: MyLBA {my}, expected {wantMy}"); ok = false; }
        if (alt != wantAlt) { Err($"{nm} header: AlternateLBA {alt}, expected {wantAlt}"); ok = false; }
        long first = BitConverter.ToInt64(h, 40), last = BitConverter.ToInt64(h, 48);
        if (first != 34) { Err($"{nm} header: FirstUsableLBA {first}, expected 34"); ok = false; }
        if (last != N - 34) { Err($"{nm} header: LastUsableLBA {last}, expected {N - 34}"); ok = false; }
        dg = new Guid(h.AsSpan(56, 16));
        long eLba = BitConverter.ToInt64(h, 72);
        long wantE = primary ? 2 : N - 33;
        if (eLba != wantE) { Err($"{nm} header: PartitionEntryLBA {eLba}, expected {wantE}"); ok = false; }
        uint cnt = BitConverter.ToUInt32(h, 80), esz = BitConverter.ToUInt32(h, 84), acrc = BitConverter.ToUInt32(h, 88);
        if (cnt != 128) { Err($"{nm} header: entry count {cnt}, expected 128"); ok = false; }
        if (esz != 128) { Err($"{nm} header: entry size {esz}, expected 128"); ok = false; }
        if (h.AsSpan(92).ToArray().Any(x => x != 0)) { Err($"{nm} header: bytes after the 92-byte header are not zero"); ok = false; }
        if (eLba >= 0 && eLba + 32 <= N)
        {
            arr = ReadAt(eLba * S, 128 * 128);
            uint ac = Crc(arr, 0, arr.Length);
            if (ac != acrc) { Err($"{nm} header: entry array CRC32 stored {acrc:X8} but computed {ac:X8}"); ok = false; }
        }
        else { Err($"{nm} header: entry array outside disk"); ok = false; }
        return ok;
    }
    bool pOk = hdrOk(1, true, out diskGuidP, out arrP);
    bool bOk = hdrOk(N - 1, false, out diskGuidB, out arrB);
    if (pOk && bOk && diskGuidP != diskGuidB) Err($"DiskGUID differs: primary {diskGuidP} backup {diskGuidB}");
    if (arrP != null && arrB != null && !arrP.AsSpan().SequenceEqual(arrB)) Err("primary and backup entry arrays differ");
    var arr = arrP ?? arrB;
    if (arr != null)
    {
        var guids = new HashSet<Guid>();
        for (int i = 0; i < 128; i++)
        {
            var e = arr.AsSpan(i * 128, 128);
            if (!e.ToArray().Any(x => x != 0)) continue;
            var type = new Guid(e.Slice(0, 16)); var uid = new Guid(e.Slice(16, 16));
            long s = BitConverter.ToInt64(e.Slice(32, 8)), en = BitConverter.ToInt64(e.Slice(40, 8));
            ulong attr = BitConverter.ToUInt64(e.Slice(48, 8));
            string name = Encoding.Unicode.GetString(e.Slice(56, 72)).TrimEnd('\0');
            if (type == Guid.Empty) { Err($"entry {i + 1}: zero type GUID but used"); continue; }
            if (uid == Guid.Empty) Err($"entry {i + 1}: zero unique GUID");
            else if (!guids.Add(uid)) Err($"entry {i + 1}: duplicate unique GUID {uid}");
            if (s < 34 || en > N - 34 || en < s) Err($"entry {i + 1}: LBA range {s}..{en} outside usable 34..{N - 34} or inverted");
            string key = type.ToString().ToUpperInvariant() switch
            {
                "EBD0A0A2-B9E5-4433-87C0-68B6B72699C7" => "basic",
                "C12A7328-F81F-11D2-BA4B-00A0C93EC93B" => "efi",
                "DE94BBA4-06D1-4D40-A16A-BFD50179D6AC" => "recovery",
                _ => type.ToString()
            };
            parts.Add((s * S, (en + 1) * S, $"{key} attr=0x{attr:X} name='{name}' guid={uid}", key, name));
        }
    }
}
else if (sig)
{
    kind = "mbr";
    for (int r = 0; r < 4; r++)
    {
        int o = 446 + 16 * r;
        int boot = mbr[o], type = mbr[o + 4];
        uint st = BitConverter.ToUInt32(mbr, o + 8), cnt = BitConverter.ToUInt32(mbr, o + 12);
        mtypes[r] = type;
        if (boot != 0 && boot != 0x80) Err($"MBR record {r + 1}: boot flag 0x{boot:X2} invalid");
        if (type == 0)
        {
            if (mbr.AsSpan(o, 16).ToArray().Any(x => x != 0)) Err($"MBR record {r + 1}: type 0 but non-zero fields");
            continue;
        }
        if (type == 0x05 || type == 0x0F || type == 0x85) Err($"MBR record {r + 1}: extended partition type 0x{type:X2} (not expected)");
        if (cnt == 0) Err($"MBR record {r + 1}: zero sector count");
        if (st < 1 || (long)st + cnt > N) Err($"MBR record {r + 1}: LBA {st}+{cnt} outside disk (N={N})");
        parts.Add(((long)st * S, ((long)st + cnt) * S, $"type 0x{type:X2} boot=0x{boot:X2}", "0x" + type.ToString("X2"), ""));
    }
    uint dsig = BitConverter.ToUInt32(mbr, 440);
    Console.WriteLine($"MBR disk signature 0x{dsig:X8}");
}

// overlap check
var sorted = parts.OrderBy(p => p.start).ToList();
for (int i = 1; i < sorted.Count; i++)
    if (sorted[i].start < sorted[i - 1].end) Err($"partitions overlap: {sorted[i - 1].start}..{sorted[i - 1].end} and {sorted[i].start}..{sorted[i].end}");

Console.WriteLine($"Table kind: {kind}   partitions: {sorted.Count}");
foreach (var p in sorted) Console.WriteLine($"  start={p.start} (LBA {p.start / S}) length={p.end - p.start} ({(p.end - p.start) / (1024.0 * 1024):F1} MiB)  {p.typeDesc}");

// expectations
if (expGpt && kind != "gpt") Err($"expected GPT, found {kind}");
if (expMbr && kind != "mbr") Err($"expected MBR, found {kind}");
if (expCount >= 0 && sorted.Count != expCount) Err($"expected {expCount} partitions, found {sorted.Count}");
foreach (var (start, minLen, type) in expEntries)
{
    var m = sorted.FirstOrDefault(p => p.start == start);
    if (m.typeKey == null) { Err($"no partition starts at byte {start}"); continue; }
    if (m.end - m.start < minLen) Err($"partition at {start} has length {m.end - m.start}, expected >= {minLen}");
    if (!string.Equals(m.typeKey, type, StringComparison.OrdinalIgnoreCase)) Err($"partition at {start} has type {m.typeKey}, expected {type}");
}

if (errors.Count == 0) { Console.WriteLine("RESULT: VALID"); return 0; }
Console.WriteLine("RESULT: INVALID");
foreach (var e in errors) Console.WriteLine("  - " + e);
return 1;
