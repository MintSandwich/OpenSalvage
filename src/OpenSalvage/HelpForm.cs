// M8 — tips and about windows.
using OpenSalvage.Core.Carving;

namespace OpenSalvage;

public static class HelpForm
{
    private static readonly (string Heading, string Body)[] Sections =
    {
        ("Before anything else",
         "Stop using the drive immediately. Every new file written to it can overwrite the data you want back. " +
         "Never install anything on it and never save recovered files to it — always recover to a different drive (for example an external disk). " +
         "If Windows offers to \"initialize\" or \"format\" the disk, say no."),
        ("Solid-state drives (SSD) and TRIM",
         "When a file is deleted from an SSD that is connected to a PC with TRIM enabled, the drive may erase the data almost immediately. " +
         "Many USB adapters and enclosures do not pass TRIM on, which is why data often survives on externally connected drives. " +
         "If a file's quality shows \"Erased\" or the preview says the data reads as all zeros, the content is gone and cannot be brought back."),
        ("Quick scan or Deep scan?",
         "Quick scan reads the file system's own records (NTFS, FAT, exFAT). It is fast and finds deleted files with their original names and folders. " +
         "Deep scan reads the whole drive looking for file signatures. It takes much longer and finds files even when the file system is gone, " +
         "but the names and folders are lost: such files are named by their position on the disk (for example \"Carved files (raw scan)\")."),
        ("Lost or deleted partitions",
         "If a partition was deleted or the disk was cleaned, run a deep scan with \"search for lost partitions\" enabled. " +
         "Found partitions are listed and scanned like normal ones, so folders and names can come back."),
        ("After a quick format",
         "A quick format only writes new, empty file system structures. The old NTFS records often remain on the disk. " +
         "A deep scan with \"find old MFT records\" enabled can rebuild names and folders from them; files that cannot be matched appear under \"Lost files\"."),
        ("Failing or noisy drives",
         "If the drive clicks, disconnects or is very slow, do not keep scanning it. Create a disk image first (the Create disk image command): " +
         "this makes an exact copy to another drive, skipping unreadable sectors, and you can then scan the image instead. " +
         "The image can be resumed if the drive disconnects."),
        ("What the Quality values mean",
         "Good: the data looks intact.\r\n" +
         "Partial: some of the space has been reused; the file may be damaged.\r\n" +
         "Poor: damaged or suspicious.\r\n" +
         "Overwritten: the space now belongs to other files; the result will most likely be garbage.\r\n" +
         "Erased: the data reads as zeros (TRIM or wiped).\r\n" +
         "No data: there is no known location for the file's data."),
        ("Preview before recovering",
         "Select a file to see a preview, the raw bytes (Hex tab) and all details. Photos and text files show directly. " +
         "Checking a few files first saves time and disk space."),
        ("Files that do not open after recovery",
         "A recovered file that will not open was most likely partly overwritten or stored in several pieces (fragmented), " +
         "which signature-based recovery cannot always put back together. Try a different program, or recover other copies if you have them."),
        ("Long scans: pause, save and resume",
         "A deep scan of a large drive can take hours. You can pause it at any time. Use Save session to store the results so far, " +
         "and Open session later to continue where you stopped — you do not need to start over."),
        ("Your drive is safe",
         "OpenSalvage only reads from the drive being recovered. The one exception is the optional Tools > Restore partition table, which writes a few sectors after saving a backup. Recovered files and images are written only to the folder you choose."),
        ("Disk shows as Unallocated after diskpart clean",
         "Copy your important files elsewhere first if you can, then use Tools > Restore partition table (undo clean). It saves a backup of the sectors it changes, and Tools > Undo a partition-table restore puts them back. " +
         "If Windows offers to format or repair the drive afterwards, always click Cancel."),
    };

    public static void ShowTips(IWin32Window? owner)
    {
        using var f = new Form
        {
            Text = "Tips for recovering your files",
            StartPosition = owner == null ? FormStartPosition.CenterScreen : FormStartPosition.CenterParent,
            ClientSize = new Size(720, 600),
            MinimumSize = new Size(480, 360),
            ShowInTaskbar = false,
            MinimizeBox = false,
            AutoScaleMode = AutoScaleMode.Dpi,
            Font = new Font("Segoe UI", 9f),
        };
        var rtb = new RichTextBox
        {
            Dock = DockStyle.Fill, ReadOnly = true, BorderStyle = BorderStyle.None, BackColor = SystemColors.Window,
            DetectUrls = false, ScrollBars = RichTextBoxScrollBars.Vertical, TabStop = false,
        };
        var close = new Button { Text = "Close", AutoSize = true, MinimumSize = new Size(90, 28), DialogResult = DialogResult.OK };
        var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding(8) };
        bottom.Controls.Add(close);
        f.Controls.Add(rtb);
        f.Controls.Add(bottom);
        f.AcceptButton = close; f.CancelButton = close;

        using var head = new Font("Segoe UI Semibold", 11f);
        using var body = new Font("Segoe UI", 9.5f);
        rtb.SelectionIndent = 12; rtb.SelectionRightIndent = 12;
        foreach (var (h, b) in Sections)
        {
            rtb.SelectionFont = head; rtb.SelectionColor = Color.FromArgb(0x1F, 0x4E, 0x79);
            rtb.AppendText(h + "\r\n");
            rtb.SelectionFont = body; rtb.SelectionColor = SystemColors.WindowText;
            rtb.AppendText(b + "\r\n\r\n");
        }
        rtb.SelectionStart = 0; rtb.SelectionLength = 0;
        rtb.ScrollToCaret();
        if (owner != null) f.ShowDialog(owner); else f.ShowDialog();
    }

    public static void ShowAbout(IWin32Window? owner)
    {
        int types = 0;
        try { types = Carver.SupportedTypes.Count; } catch (Exception) { types = 0; }
        string version = Application.ProductVersion;
        int plus = version.IndexOf('+');
        if (plus > 0) version = version[..plus];

        using var f = new Form
        {
            Text = "About OpenSalvage",
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = owner == null ? FormStartPosition.CenterScreen : FormStartPosition.CenterParent,
            MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = false,
            AutoScaleMode = AutoScaleMode.Dpi,
            Font = new Font("Segoe UI", 9f),
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(16),
        };
        var panel = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, Dock = DockStyle.Fill, MinimumSize = new Size(380, 0) };
        panel.Controls.Add(new Label { Text = "OpenSalvage", AutoSize = true, Font = new Font("Segoe UI Semibold", 18f), Margin = new Padding(0, 0, 0, 2) });
        panel.Controls.Add(new Label { Text = "Version " + version, AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(0, 0, 0, 10) });
        panel.Controls.Add(new Label
        {
            Text = "Free and unlimited — no size or file-type limits. Reads the drive being recovered; the only write is the optional partition-table restore, with backup and undo.",
            AutoSize = true, MaximumSize = new Size(400, 0), Margin = new Padding(0, 0, 0, 10),
        });
        panel.Controls.Add(new Label
        {
            Text = "File systems: NTFS, FAT12, FAT16, FAT32 and exFAT.\r\n" +
                   (types > 0 ? $"Signature search (carving): {types} file types." : "Signature search (carving) for many file types."),
            AutoSize = true, MaximumSize = new Size(400, 0), Margin = new Padding(0, 0, 0, 14),
        });
        var ok = new Button { Text = "OK", AutoSize = true, MinimumSize = new Size(90, 28), DialogResult = DialogResult.OK, Anchor = AnchorStyles.Right };
        panel.Controls.Add(ok);
        f.Controls.Add(panel);
        f.AcceptButton = ok; f.CancelButton = ok;
        if (owner != null) f.ShowDialog(owner); else f.ShowDialog();
    }
}
