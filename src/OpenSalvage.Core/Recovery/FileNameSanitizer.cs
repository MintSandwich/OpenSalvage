namespace OpenSalvage.Core.Recovery;

/// <summary>Turns arbitrary (possibly corrupt) names into safe single Windows path components.</summary>
public static class FileNameSanitizer
{
    private const int MaxLength = 200;
    private static readonly HashSet<char> Invalid = new(Path.GetInvalidFileNameChars()) { '<', '>', ':', '"', '/', (char)92, '|', '?', '*' };

    public static string Sanitize(string name)
    {
        if (string.IsNullOrEmpty(name)) return "unnamed";
        var chars = name.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            char c = chars[i];
            if (c < 32 || c == 127 || (c >= 0x80 && c < 0xA0) || Invalid.Contains(c)) chars[i] = '_';
            else if (char.IsSurrogate(c))
            {
                // keep only well-formed surrogate pairs
                if (char.IsHighSurrogate(c) && i + 1 < chars.Length && char.IsLowSurrogate(chars[i + 1])) i++;
                else chars[i] = '_';
            }
        }
        string s = new string(chars).TrimEnd(' ', '.');
        if (s.Length == 0) return "unnamed";

        if (s.Length > MaxLength)
        {
            int dot = s.LastIndexOf('.');
            string ext = dot > 0 ? s[dot..] : "";
            if (ext.Length > 32) ext = ext[..32];
            int keep = MaxLength - ext.Length;
            string stem = dot > 0 ? s[..dot] : s;
            if (stem.Length > keep) stem = stem[..keep];
            if (stem.Length > 0 && char.IsHighSurrogate(stem[^1])) stem = stem[..^1];
            s = (stem + ext).TrimEnd(' ', '.');
            if (s.Length == 0) return "unnamed";
        }

        int d = s.IndexOf('.');
        string bare = (d >= 0 ? s[..d] : s).TrimEnd(' ');
        if (IsReserved(bare)) s = "_" + s;
        return s;
    }

    private static bool IsReserved(string bare)
    {
        if (bare.Length == 3)
            return bare.Equals("CON", StringComparison.OrdinalIgnoreCase) || bare.Equals("PRN", StringComparison.OrdinalIgnoreCase)
                || bare.Equals("AUX", StringComparison.OrdinalIgnoreCase) || bare.Equals("NUL", StringComparison.OrdinalIgnoreCase);
        if (bare.Length == 4 && (bare.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || bare.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)))
            return bare[3] >= '1' && bare[3] <= '9';
        return false;
    }
}
