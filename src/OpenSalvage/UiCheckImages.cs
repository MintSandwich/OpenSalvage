using System.Drawing.Imaging;
using System.Windows.Forms.VisualStyles;

namespace OpenSalvage;

/// <summary>Tri-state check box images (unchecked / checked / mixed) for TreeView and ListView StateImageList.</summary>
internal static class UiCheckImages
{
    public const int Unchecked = 0, Checked = 1, Mixed = 2;

    public static ImageList Create(Control owner)
    {
        int dpi = Math.Max(96, owner.DeviceDpi);
        Size glyph;
        using (var probe = new Bitmap(1, 1))
        using (var g0 = Graphics.FromImage(probe))
            glyph = CheckBoxRenderer.GetGlyphSize(g0, CheckBoxState.UncheckedNormal);
        int side = Math.Max(Math.Max(glyph.Width, glyph.Height), (int)Math.Round(16.0 * dpi / 96.0));
        var il = new ImageList { ColorDepth = ColorDepth.Depth32Bit, ImageSize = new Size(side, side) };
        CheckBoxState[] states = { CheckBoxState.UncheckedNormal, CheckBoxState.CheckedNormal, CheckBoxState.MixedNormal };
        foreach (var st in states)
        {
            using var bmp = new Bitmap(side, side, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);
                CheckBoxRenderer.DrawCheckBox(g, new Point((side - glyph.Width) / 2, (side - glyph.Height) / 2), st);
            }
            il.Images.Add((Bitmap)bmp.Clone());
        }
        return il;
    }
}
