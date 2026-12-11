using System.Text;

namespace DriveInventory.Report;

/// <summary>
/// Looks up the asset tag (operator label) last recorded for a drive serial number in earlier result CSVs
/// (every *.csv in the results folder, any column layout that has drive_serial and asset_tag).
/// </summary>
public sealed class AssetTags
{
    private readonly Dictionary<string, (string Timestamp, string Tag)> _bySerial = new(StringComparer.OrdinalIgnoreCase);

    public static AssetTags Load(string folder)
    {
        var t = new AssetTags();
        if (!Directory.Exists(folder)) return t;
        foreach (var file in Directory.EnumerateFiles(folder, "*.csv"))
        {
            try { t.Add(file); }
            catch (IOException) { /* file open elsewhere - skip it */ }
        }
        return t;
    }

    /// <summary>Most recent non-empty tag for this serial, or null.</summary>
    public string? Find(string? serial) =>
        !string.IsNullOrWhiteSpace(serial) && _bySerial.TryGetValue(serial.Trim(), out var v) ? v.Tag : null;

    private void Add(string file)
    {
        using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var sr = new StreamReader(fs, Encoding.UTF8);
        var header = sr.ReadLine();
        if (header is null) return;
        var cols = Split(header);
        int iSerial = cols.IndexOf("drive_serial"), iTag = cols.IndexOf("asset_tag"), iTime = cols.IndexOf("timestamp");
        if (iSerial < 0 || iTag < 0) return;
        string? line;
        while ((line = sr.ReadLine()) is not null)
        {
            var f = Split(line);
            if (f.Count <= Math.Max(iSerial, iTag)) continue;
            string serial = f[iSerial].Trim(), tag = f[iTag].Trim();
            string time = iTime >= 0 && iTime < f.Count ? f[iTime] : "";
            if (serial.Length == 0 || tag.Length == 0) continue;
            // timestamps are "yyyy-MM-dd HH:mm:ss", so string order = time order
            if (!_bySerial.TryGetValue(serial, out var cur) || string.CompareOrdinal(time, cur.Timestamp) >= 0)
                _bySerial[serial] = (time, tag);
        }
    }

    /// <summary>Split one CSV line (quoted fields with "" escapes; no embedded newlines - CsvLog removes them).</summary>
    private static List<string> Split(string line)
    {
        var res = new List<string>();
        var sb = new StringBuilder();
        bool q = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (q)
            {
                if (c == '"' && i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                else if (c == '"') q = false;
                else sb.Append(c);
            }
            else if (c == '"') q = true;
            else if (c == ',') { res.Add(sb.ToString()); sb.Clear(); }
            else sb.Append(c);
        }
        res.Add(sb.ToString());
        return res;
    }
}
