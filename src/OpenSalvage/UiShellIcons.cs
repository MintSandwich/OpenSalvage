using System.Runtime.InteropServices;
using OpenSalvage.Core;

namespace OpenSalvage;

/// <summary>Small shell icons per file extension, cached in an ImageList (UI thread only).</summary>
internal sealed class UiShellIcons : IDisposable
{
    private const uint SHGFI_ICON = 0x100, SHGFI_SMALLICON = 0x1, SHGFI_USEFILEATTRIBUTES = 0x10;
    private const uint FILE_ATTRIBUTE_DIRECTORY = 0x10, FILE_ATTRIBUTE_NORMAL = 0x80;
    private const int MaxCachedExtensions = 400;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string pszPath, uint dwFileAttributes, ref SHFILEINFO psfi, uint cbFileInfo, uint uFlags);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr hIcon);
    [DllImport("user32.dll")] private static extern int GetSystemMetricsForDpi(int nIndex, uint dpi);

    private readonly Dictionary<string, int> _cache = new(StringComparer.OrdinalIgnoreCase);
    private int _folder = -1, _generic = -1;

    public ImageList Images { get; }

    public UiShellIcons(Control owner)
    {
        int side = 16;
        try { side = Math.Max(16, GetSystemMetricsForDpi(49, (uint)Math.Max(96, owner.DeviceDpi))); } catch (Exception) { }
        Images = new ImageList { ColorDepth = ColorDepth.Depth32Bit, ImageSize = new Size(side, side) };
    }

    public int FolderIndex => _folder >= 0 ? _folder : (_folder = AddIcon("folder", FILE_ATTRIBUTE_DIRECTORY));
    private int GenericIndex => _generic >= 0 ? _generic : (_generic = AddIcon("file", FILE_ATTRIBUTE_NORMAL));

    public int GetIndex(RecoveredItem item)
    {
        if (item.IsDirectory) return FolderIndex;
        string ext = item.Extension;
        if (ext.Length == 0 || ext.Length > 12 || ext.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return GenericIndex;
        if (_cache.TryGetValue(ext, out int idx)) return idx;
        if (_cache.Count >= MaxCachedExtensions) return GenericIndex;
        idx = AddIcon("x." + ext, FILE_ATTRIBUTE_NORMAL);
        _cache[ext] = idx;
        return idx;
    }

    private int AddIcon(string fakeName, uint attrs)
    {
        try
        {
            var sfi = new SHFILEINFO();
            IntPtr r = SHGetFileInfo(fakeName, attrs, ref sfi, (uint)Marshal.SizeOf<SHFILEINFO>(),
                SHGFI_ICON | SHGFI_SMALLICON | SHGFI_USEFILEATTRIBUTES);
            if (r != IntPtr.Zero && sfi.hIcon != IntPtr.Zero)
            {
                try
                {
                    using var icon = Icon.FromHandle(sfi.hIcon);
                    using var bmp = icon.ToBitmap();
                    Images.Images.Add((Bitmap)bmp.Clone());
                    return Images.Images.Count - 1;
                }
                finally { DestroyIcon(sfi.hIcon); }
            }
        }
        catch (Exception) { /* fall through to blank icon */ }
        using var blank = new Bitmap(Images.ImageSize.Width, Images.ImageSize.Height);
        Images.Images.Add((Bitmap)blank.Clone());
        return Images.Images.Count - 1;
    }

    public void Dispose() => Images.Dispose();
}
