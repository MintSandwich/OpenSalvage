// Builds a 160 MiB MBR+FAT32 image holding every file of tests\data-manifest.csv, then simulates `diskpart clean`
// (zeroes the first and last 1 MiB). No admin rights needed.
// Usage: dotnet run make-cleaned-image.cs <testsDir> <output.img> [2part]
// "2part": 132 MiB, two 64 MiB FAT32 partitions (1-sector clusters) at 1 MiB and 66 MiB instead of one 158 MiB partition at 1 MiB.
using System.Text;

string tests = args[0], outPath = args[1];
string dataDir = Path.Combine(tests, "data");
bool twoPart = args.Length > 2 && args[2] == "2part";
const int SS = 512, Reserved = 32, NumFats = 2;
int SPC = twoPart ? 1 : 2;
int ClusterBytes = SS * SPC;
long totalBytes = (twoPart ? 132L : 160L) << 20;
long[] partLbas = twoPart ? new long[] { 2048, 135168 } : new long[] { 2048 };
long partSectors = ((twoPart ? 64L : 158L) << 20) / SS;

// ---- directory tree
var root = new Dir("");
foreach (var line in File.ReadAllLines(Path.Combine(tests, "data-manifest.csv"), Encoding.UTF8).Skip(1))
{
    if (string.IsNullOrWhiteSpace(line)) continue;
    string rel = line.Split("\",\"")[0].TrimStart('\uFEFF').Trim('"');
    var d = root;
    var segs = rel.Split('\\');
    for (int i = 0; i < segs.Length - 1; i++) d = d.Sub(segs[i]);
    d.Files.Add(new FileNode(segs[^1], File.ReadAllBytes(Path.Combine(dataDir, rel))));
}

// ---- layout: names, entries
var dirs = new List<Dir>();
void Collect(Dir d) { dirs.Add(d); foreach (var s in d.Subs) Collect(s); }
Collect(root);
foreach (var d in dirs) d.BuildEntries();

var img = new byte[totalBytes];
string info = "";
foreach (long PartLba in partLbas)
{
// ---- geometry
long fatSectors = 1;
for (int i = 0; i < 20; i++)
{
    long clusters = (partSectors - Reserved - NumFats * fatSectors) / SPC;
    fatSectors = ((clusters + 2) * 4 + SS - 1) / SS;
}
long clusterCount = (partSectors - Reserved - NumFats * fatSectors) / SPC;
while ((clusterCount + 2) * 4 > fatSectors * SS) { fatSectors++; clusterCount = (partSectors - Reserved - NumFats * fatSectors) / SPC; }  // the fixed-point loop can oscillate
if (clusterCount < 65525) throw new Exception("cluster count too small for FAT32");
long dataStart = Reserved + NumFats * fatSectors;

// ---- cluster allocation
int next = 2;
var fat = new uint[clusterCount + 2];
fat[0] = 0x0FFFFFF8; fat[1] = 0x0FFFFFFF;
int Alloc(long bytes)
{
    int n = (int)((bytes + ClusterBytes - 1) / ClusterBytes);
    if (n == 0) return 0;
    int first = next;
    for (int i = 0; i < n; i++) fat[first + i] = i == n - 1 ? 0x0FFFFFFFu : (uint)(first + i + 1);
    next += n;
    if (next > clusterCount + 2) throw new Exception("image too small");
    return first;
}
foreach (var d in dirs) d.Cluster = Alloc(d.EntryBytes());
foreach (var d in dirs) foreach (var f in d.Files) f.Cluster = Alloc(f.Data.Length);

long partOff = (long)PartLba * SS;
long Sec(long s) => partOff + s * SS;
long ClusterOff(int c) => Sec(dataStart + (long)(c - 2) * SPC);

// MBR
img[510] = 0x55; img[511] = 0xAA;
int pe = 446;
img[pe] = 0x80; img[pe + 1] = 0xFE; img[pe + 2] = 0xFF; img[pe + 3] = 0xFF; img[pe + 4] = 0x0C;
img[pe + 5] = 0xFE; img[pe + 6] = 0xFF; img[pe + 7] = 0xFF;
BitConverter.GetBytes((uint)PartLba).CopyTo(img, pe + 8);
BitConverter.GetBytes((uint)partSectors).CopyTo(img, pe + 12);
BitConverter.GetBytes(0xC1EA17E5u).CopyTo(img, 440);

// boot sector
var bs = new byte[SS];
bs[0] = 0xEB; bs[1] = 0x58; bs[2] = 0x90;
Encoding.ASCII.GetBytes("MSWIN4.1").CopyTo(bs, 3);
BitConverter.GetBytes((ushort)SS).CopyTo(bs, 11);
bs[13] = (byte)SPC;
BitConverter.GetBytes((ushort)Reserved).CopyTo(bs, 14);
bs[16] = NumFats;
bs[21] = 0xF8;
BitConverter.GetBytes((ushort)63).CopyTo(bs, 24);
BitConverter.GetBytes((ushort)255).CopyTo(bs, 26);
BitConverter.GetBytes((uint)PartLba).CopyTo(bs, 28);
BitConverter.GetBytes((uint)partSectors).CopyTo(bs, 32);
BitConverter.GetBytes((uint)fatSectors).CopyTo(bs, 36);
BitConverter.GetBytes((uint)2).CopyTo(bs, 44);        // root cluster
BitConverter.GetBytes((ushort)1).CopyTo(bs, 48);      // FSInfo
BitConverter.GetBytes((ushort)6).CopyTo(bs, 50);      // backup boot sector
bs[64] = 0x80; bs[66] = 0x29;
BitConverter.GetBytes(0x1234ABCDu).CopyTo(bs, 67);
Encoding.ASCII.GetBytes("CLEANTEST  ").CopyTo(bs, 71);
Encoding.ASCII.GetBytes("FAT32   ").CopyTo(bs, 82);
bs[510] = 0x55; bs[511] = 0xAA;

// FSInfo
var fsi = new byte[SS];
BitConverter.GetBytes(0x41615252u).CopyTo(fsi, 0);
BitConverter.GetBytes(0x61417272u).CopyTo(fsi, 484);
BitConverter.GetBytes((uint)(clusterCount + 2 - next)).CopyTo(fsi, 488);
BitConverter.GetBytes((uint)next).CopyTo(fsi, 492);
BitConverter.GetBytes(0xAA550000u).CopyTo(fsi, 508);
var sec2 = new byte[SS];
sec2[510] = 0x55; sec2[511] = 0xAA;

foreach (long baseSec in new long[] { 0, 6 })
{
    bs.CopyTo(img, Sec(baseSec)); fsi.CopyTo(img, Sec(baseSec + 1)); sec2.CopyTo(img, Sec(baseSec + 2));
}

// FATs
var fatBytes = new byte[fatSectors * SS];
for (int i = 0; i < fat.Length; i++) BitConverter.GetBytes(fat[i]).CopyTo(fatBytes, i * 4);
for (int k = 0; k < NumFats; k++) fatBytes.CopyTo(img, Sec(Reserved + k * fatSectors));

// directories and file data
foreach (var d in dirs)
{
    var bytes = d.Serialize(d == root ? 2 : d.Cluster, d == root ? 0 : d.Parent!.Cluster == 2 && d.Parent == root ? 0 : d.Parent!.Cluster);
    WriteChain(d.Cluster, bytes);
    foreach (var f in d.Files) if (f.Cluster != 0) WriteChain(f.Cluster, f.Data);
}
void WriteChain(int first, byte[] data) => data.CopyTo(img, ClusterOff(first)); // contiguous by construction
info += $"{(info == "" ? "" : "; ")}FAT32 at LBA {PartLba}, {clusterCount} clusters, {next - 2} clusters used";
}

// simulate `diskpart clean`
Array.Clear(img, 0, 1 << 20);
Array.Clear(img, img.Length - (1 << 20), 1 << 20);
Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
File.WriteAllBytes(outPath, img);
Console.WriteLine($"Wrote {outPath}: {totalBytes >> 20} MiB, {info}, {dirs.Count} dirs, {dirs.Sum(d => d.Files.Count)} files");

// ============================================================================================
sealed class FileNode { public string Name; public byte[] Data; public int Cluster; public FileNode(string n, byte[] d) { Name = n; Data = d; } }

sealed class Dir
{
    public string Name; public Dir? Parent; public int Cluster;
    public List<Dir> Subs = new(); public List<FileNode> Files = new();
    List<(string Long, string Short, bool IsDir, object Node)> _ents = new();
    public Dir(string n) { Name = n; }
    public Dir Sub(string n)
    {
        var d = Subs.FirstOrDefault(s => s.Name == n);
        if (d == null) { d = new Dir(n) { Parent = this }; Subs.Add(d); }
        return d;
    }

    public void BuildEntries()
    {
        var used = new HashSet<string>();
        foreach (var d in Subs) _ents.Add((d.Name, Alias(d.Name, used), true, d));
        foreach (var f in Files) _ents.Add((f.Name, Alias(f.Name, used), false, f));
    }

    static string Alias(string name, HashSet<string> used)
    {
        string Clean(string s) => new string(s.ToUpperInvariant().Where(c => c != ' ' && c != '.').Select(c =>
            (c < 128 && (char.IsLetterOrDigit(c) || "$%'-_@~`!(){}^#&".Contains(c))) ? c : '_').ToArray());
        int dot = name.LastIndexOf('.');
        string b = Clean(dot > 0 ? name[..dot] : name), e = dot > 0 ? Clean(name[(dot + 1)..]) : "";
        if (e.Length > 3) e = e[..3];
        for (int n = 1; ; n++)
        {
            string tail = "~" + n;
            string cand = (b.Length > 8 - tail.Length ? b[..(8 - tail.Length)] : b) + tail;
            string full = cand + "." + e;
            if (used.Add(full)) return cand.PadRight(8) + e.PadRight(3);
        }
    }

    static byte Checksum(byte[] s11)
    {
        byte sum = 0;
        foreach (byte c in s11) sum = (byte)(((sum & 1) << 7) + (sum >> 1) + c);
        return sum;
    }

    int EntryCount() => (this == null ? 0 : 0) + _ents.Sum(e => 1 + (e.Long.Length + 12) / 13) + (Parent == null ? 1 : 2);
    public int EntryBytes() => EntryCount() * 32;

    static void Stamp(byte[] b, int o, int cluster, long size)
    {
        ushort date = (ushort)(((2024 - 1980) << 9) | (1 << 5) | 15), time = (ushort)(12 << 11);
        BitConverter.GetBytes(time).CopyTo(b, o + 14); BitConverter.GetBytes(date).CopyTo(b, o + 16);
        BitConverter.GetBytes(date).CopyTo(b, o + 18);
        BitConverter.GetBytes((ushort)(cluster >> 16)).CopyTo(b, o + 20);
        BitConverter.GetBytes(time).CopyTo(b, o + 22); BitConverter.GetBytes(date).CopyTo(b, o + 24);
        BitConverter.GetBytes((ushort)(cluster & 0xFFFF)).CopyTo(b, o + 26);
        BitConverter.GetBytes((uint)size).CopyTo(b, o + 28);
    }

    public byte[] Serialize(int selfCluster, int parentCluster)
    {
        var buf = new byte[EntryBytes()];
        int p = 0;
        if (Parent == null)
        {
            Encoding.ASCII.GetBytes("CLEANTEST  ").CopyTo(buf, p); buf[p + 11] = 0x08; Stamp(buf, p, 0, 0); p += 32;
        }
        else
        {
            Encoding.ASCII.GetBytes(".          ").CopyTo(buf, p); buf[p + 11] = 0x10; Stamp(buf, p, selfCluster, 0); p += 32;
            Encoding.ASCII.GetBytes("..         ").CopyTo(buf, p); buf[p + 11] = 0x10; Stamp(buf, p, parentCluster, 0); p += 32;
        }
        foreach (var (lng, sh, isDir, node) in _ents)
        {
            var s11 = Encoding.ASCII.GetBytes(sh);
            byte ck = Checksum(s11);
            int n = (lng.Length + 12) / 13;
            var chars = new ushort[n * 13];
            for (int i = 0; i < chars.Length; i++) chars[i] = i < lng.Length ? lng[i] : i == lng.Length ? (ushort)0 : (ushort)0xFFFF;
            for (int seq = n; seq >= 1; seq--)
            {
                buf[p] = (byte)(seq | (seq == n ? 0x40 : 0));
                buf[p + 11] = 0x0F; buf[p + 13] = ck;
                int[] offs = { 1, 3, 5, 7, 9, 14, 16, 18, 20, 22, 24, 28, 30 };
                for (int k = 0; k < 13; k++) BitConverter.GetBytes(chars[(seq - 1) * 13 + k]).CopyTo(buf, p + offs[k]);
                p += 32;
            }
            s11.CopyTo(buf, p);
            if (isDir) { buf[p + 11] = 0x10; Stamp(buf, p, ((Dir)node).Cluster, 0); }
            else { buf[p + 11] = 0x20; var f = (FileNode)node; Stamp(buf, p, f.Cluster, f.Data.Length); }
            p += 32;
        }
        return buf;
    }
}
