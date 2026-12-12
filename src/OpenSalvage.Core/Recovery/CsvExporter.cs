using System.Text;

namespace OpenSalvage.Core.Recovery;

public static class CsvExporter
{
    /// <summary>Writes one CSV row per item (RFC 4180, UTF-8 with BOM).</summary>
    public static void Export(ScanSession session, IEnumerable<RecoveredItem> items, string path)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(items);
        ArgumentException.ThrowIfNullOrEmpty(path);
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16);
        using var w = new StreamWriter(fs, new UTF8Encoding(true), 1 << 16) { NewLine = "\r\n" };
        w.WriteLine("Path,Name,Size,Deleted,Source,Quality,Category,Created (UTC ISO),Modified (UTC ISO),FirstOffset,Note");
        var sb = new StringBuilder(512);
        foreach (var it in items)
        {
            sb.Clear();
            sb.Append(Field(session.GetPath(it))).Append(',')
              .Append(Field(it.Name)).Append(',')
              .Append(it.Size).Append(',')
              .Append(it.IsDeleted ? "Yes" : "No").Append(',')
              .Append(it.Source).Append(',')
              .Append(it.Quality).Append(',')
              .Append(Field(FileTypes.CategoryName(it.Category))).Append(',')
              .Append(Iso(it.CreatedUtcTicks)).Append(',')
              .Append(Iso(it.ModifiedUtcTicks)).Append(',')
              .Append(it.FirstDataOffset >= 0 ? it.FirstDataOffset.ToString() : "").Append(',')
              .Append(Field(it.Note ?? ""));
            w.WriteLine(sb.ToString());
        }
    }

    internal static string Iso(long ticks)
    {
        if (ticks <= 0 || ticks > DateTime.MaxValue.Ticks) return "";
        return new DateTime(ticks, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>RFC 4180 field quoting.</summary>
    internal static string Field(string s)
    {
        if (s.Length == 0) return "";
        if (s.AsSpan().IndexOfAny(",\"\r\n") < 0) return s;
        return "\"" + s.Replace("\"", "\"\"") + "\"";
    }
}
