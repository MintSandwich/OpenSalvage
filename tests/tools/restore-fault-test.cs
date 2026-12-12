// Fault-injection test of PartitionTableRestorer.Apply (rollback) and Undo. File-based app that references the Core project.
// It reaches the internal test seams SectorTarget.TestBeforeIo / TestAfterRead through [InternalsVisibleTo("restore-fault-test")];
// the seams are null in the product and cannot be set from the CLI, the GUI, the environment or a file.
// Usage: dotnet run restore-fault-test.cs -- <source image (cleaned, with one or more lost partitions)> <work dir>
// Works on COPIES under <work dir> only.
#:property TargetFramework=net10.0-windows
#:property AllowUnsafeBlocks=true
#:project ../../src/OpenSalvage.Core/OpenSalvage.Core.csproj
using System.Security.Cryptography;
using OpenSalvage.Core;
using OpenSalvage.Core.IO;
using OpenSalvage.Core.Partitions;

if (args.Length < 2) { Console.Error.WriteLine("usage: restore-fault-test <image> <workdir>"); return 2; }
string src = Path.GetFullPath(args[0]), work = Path.GetFullPath(args[1]);
Directory.CreateDirectory(work);
int failures = 0, checks = 0;
void Check(string name, bool ok, string detail = "")
{
    checks++;
    Console.WriteLine((ok ? "PASS: " : "FAIL: ") + name + (ok || detail.Length == 0 ? "" : "  -> " + detail));
    if (!ok) failures++;
}
string Hash(string p) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p)));
string origHash = Hash(src);

(string img, string bak, RestorePlan plan) Prepare(string tag)
{
    string img = Path.Combine(work, $"fault-{tag}.img"), bak = Path.Combine(work, $"fault-{tag}.osptbak");
    File.Delete(bak); File.Delete(bak + ".txt");
    File.Copy(src, img, true);
    using var disk = DiskReader.Open(img);
    var known = PartitionReader.Read(disk);
    var lost = LostPartitionProbe.Probe(disk, known, new OperationControl());
    var cands = PartitionTableWriter.Candidates(lost);
    var entries = new List<RestoreEntry>();
    foreach (var p in PartitionTableWriter.DefaultSelection(cands)) { var e = RestoreEntry.From(p); e.Type = PartitionTableWriter.SuggestType(disk, p); entries.Add(e); }
    return (img, bak, PartitionTableWriter.BuildPlan(disk, TableStyle.Gpt, entries));
}

void Reset() { SectorTarget.TestBeforeIo = null; SectorTarget.TestAfterRead = null; }

// Scenario: throw on write number `failAt` (1-based) of the apply phase; later writes only fail when `failAllAfter`.
RestoreResult RunWriteFault(string tag, int failAt, bool failAllAfter, out string img, out string bak, out int writeCount)
{
    var (i, b, plan) = Prepare(tag);
    img = i; bak = b; writeCount = plan.Writes.Count;
    int n = 0;
    SectorTarget.TestBeforeIo = (op, off, len) =>
    {
        if (op != "write") return;
        n++;
        if (n == failAt || (failAllAfter && n > failAt)) throw new IOException($"injected write failure #{n}");
    };
    try { return PartitionTableRestorer.Apply(plan, bak, false, null); }
    finally { Reset(); }
}

{
    var (_, _, p0) = Prepare("probe");
    Console.WriteLine($"plan has {p0.Writes.Count} writes");
    int last = p0.Writes.Count, mid = (last + 1) / 2;
    foreach (int k in new[] { 1, mid, last })
    {
        var r = RunWriteFault($"w{k}", k, false, out var img, out var bak, out _);
        Check($"write #{k}/{last} fails: not successful, not refused", !r.Success && !r.Refused, r.Message);
        Check($"write #{k}/{last} fails: RolledBack = true", r.RolledBack, r.Message);
        Check($"write #{k}/{last} fails: image byte-identical to the original", Hash(img) == origHash);
        Check($"write #{k}/{last} fails: backup file exists and is not the description", File.Exists(bak) && PartitionTableRestorer.ReadBackup(bak).Ranges.Count == last);
    }

    // verification failure: the first read-back after the planned flush returns wrong bytes
    {
        var (img, bak, plan) = Prepare("verify");
        bool flushed = false, corrupted = false;
        SectorTarget.TestBeforeIo = (op, off, len) => { if (op == "flush" && !flushed) flushed = true; };
        SectorTarget.TestAfterRead = (off, data) => { if (flushed && !corrupted) { corrupted = true; data[0] ^= 0xFF; } };
        RestoreResult r;
        try { r = PartitionTableRestorer.Apply(plan, bak, false, null); } finally { Reset(); }
        Check("verification failure: injected", corrupted);
        Check("verification failure: not successful", !r.Success && !r.Refused, r.Message);
        Check("verification failure: RolledBack = true", r.RolledBack, r.Message);
        Check("verification failure: image byte-identical to the original", Hash(img) == origHash);
    }

    // verification failure of the very last range (all writes were done)
    {
        var (img, bak, plan) = Prepare("verify-last");
        bool flushed = false; int reads = 0;
        SectorTarget.TestBeforeIo = (op, off, len) => { if (op == "flush") flushed = true; };
        SectorTarget.TestAfterRead = (off, data) => { if (flushed && ++reads == plan.Writes.Count) data[^1] ^= 0x01; };
        RestoreResult r;
        try { r = PartitionTableRestorer.Apply(plan, bak, false, null); } finally { Reset(); }
        Check("verify-last: not successful and RolledBack", !r.Success && r.RolledBack, r.Message);
        Check("verify-last: image byte-identical to the original", Hash(img) == origHash);
    }

    // write-protected disk: every write fails, nothing ever changed -> the read-back proves it, so the rollback counts as done
    {
        var r = RunWriteFault("wp", 1, true, out var img, out _, out _);
        Check("all writes fail (write-protected): not successful", !r.Success, r.Message);
        Check("all writes fail: RolledBack = true (read-back proves the original sectors)", r.RolledBack, r.Message);
        Check("all writes fail: image byte-identical to the original", Hash(img) == origHash);
    }

    // failing rollback: write #3 fails and every later write (the rollback's too) fails as well
    {
        int k = Math.Min(3, last);
        var r = RunWriteFault("rbfail", k, true, out var img, out var bak, out _);
        Check("failing rollback: not successful", !r.Success && !r.Refused, r.Message);
        Check("failing rollback: RolledBack = false (reported honestly)", !r.RolledBack, r.Message);
        Check("failing rollback: message says putting the sectors back failed and names the backup", r.Message.Contains("also failed") && r.Message.Contains(bak), r.Message);
        Check("failing rollback: the disk really is changed (test sanity)", Hash(img) != origHash);
        // the documented recovery: undo with the backup (hooks are cleared now)
        var u = PartitionTableRestorer.Undo(bak, img, false, null);
        Check("failing rollback: Undo of the half-written state succeeds without force", u.Success, u.Message);
        Check("failing rollback: Undo restores the original image byte for byte", Hash(img) == origHash);
    }

    // a write that fails on the very last range and then a rollback whose FLUSH fails but whose writes land
    {
        var (img, bak, plan) = Prepare("flushfail");
        int writes = 0; bool applyFlushSeen = false;
        SectorTarget.TestBeforeIo = (op, off, len) =>
        {
            if (op == "write") { writes++; if (writes == plan.Writes.Count) throw new IOException("injected last-write failure"); }
            if (op == "flush") { if (!applyFlushSeen) applyFlushSeen = true; throw new IOException("injected flush failure"); }
        };
        RestoreResult r;
        try { r = PartitionTableRestorer.Apply(plan, bak, false, null); } finally { Reset(); }
        Check("flush failure in rollback but data reads back: image identical", Hash(img) == origHash);
        Check("flush failure in rollback but data reads back: RolledBack = true", r.RolledBack && !r.Success, r.Message);
    }

    // Undo that fails half way: the next Undo finishes it without force
    {
        var (img, bak, plan) = Prepare("undo-half");
        var ok = PartitionTableRestorer.Apply(plan, bak, false, null);
        Check("undo-half: setup restore succeeded", ok.Success, ok.Message);
        int w = 0;
        SectorTarget.TestBeforeIo = (op, off, len) => { if (op == "write" && ++w == 2) throw new IOException("injected undo failure"); };
        RestoreResult u1;
        try { u1 = PartitionTableRestorer.Undo(bak, img, false, null); } finally { Reset(); }
        Check("undo-half: first undo reports failure", !u1.Success && !u1.Refused, u1.Message);
        var u2 = PartitionTableRestorer.Undo(bak, img, false, null);
        Check("undo-half: second undo finishes without force", u2.Success, u2.Message);
        Check("undo-half: image byte-identical to the original", Hash(img) == origHash);
    }

    // a backup named *.txt must be refused, never overwritten by the description
    {
        var (img, _, plan) = Prepare("txt");
        string bad = Path.Combine(work, "fault-txt.txt"); File.Delete(bad);
        var r = PartitionTableRestorer.Apply(plan, bad, false, null);
        Check("backup named .txt is refused before anything is written", r.Refused && !File.Exists(bad) && Hash(img) == origHash, r.Message);
    }
}
Check("the source image was not touched", Hash(src) == origHash);
Console.WriteLine($"{checks - failures}/{checks} checks passed");
Console.WriteLine(failures == 0 ? "RESULT: PASS" : $"RESULT: FAIL ({failures})");
return failures == 0 ? 0 : 1;
