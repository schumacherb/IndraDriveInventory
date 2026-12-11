using System.Text;

namespace DriveInventory.Report;

/// <summary>
/// Appends rows to a CSV. If the existing file has a different header (field list changed),
/// a new dated file is started next to it instead of mixing column layouts.
/// </summary>
public sealed class CsvLog
{
    public string Path { get; }
    private readonly IReadOnlyList<string> _columns;
    private readonly IOperator _op;

    public CsvLog(string path, IReadOnlyList<string> columns, IOperator op)
    {
        _columns = columns;
        _op = op;
        var header = Line(columns);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!);
        if (File.Exists(path))
        {
            var existing = File.ReadLines(path).FirstOrDefault();
            if (existing is not null && existing != header)
            {
                var dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!;
                var name = System.IO.Path.GetFileNameWithoutExtension(path);
                path = System.IO.Path.Combine(dir, $"{name}_{DateTime.Now:yyyyMMdd_HHmmss}.csv");
                _op.WriteLine($"Note: column layout changed; writing to new file {path}");
            }
        }
        Path = path;
        if (!File.Exists(Path)) File.WriteAllText(Path, header + Environment.NewLine, new UTF8Encoding(true));
    }

    public void Append(IReadOnlyDictionary<string, string?> row)
    {
        var line = Line(_columns.Select(c => row.TryGetValue(c, out var v) ? v ?? "" : ""));
        // Retry briefly in case the file is open in Excel (which locks it).
        for (int attempt = 0; ; attempt++)
        {
            try { File.AppendAllText(Path, line + Environment.NewLine, Encoding.UTF8); return; }
            catch (IOException) when (attempt < 2) { Thread.Sleep(500); }
            catch (IOException)
            {
                _op.Ask($"Cannot write {Path} (open in Excel?). Close it and press Enter to retry: ");
                attempt = -1;
            }
        }
    }

    private static string Line(IEnumerable<string> values) => string.Join(",", values.Select(Escape));

    private static string Escape(string v)
    {
        v = v.Replace("\r", " ").Replace("\n", " ");
        return v.IndexOfAny([',', '"']) >= 0 || v.StartsWith(' ') || v.EndsWith(' ')
            ? "\"" + v.Replace("\"", "\"\"") + "\""
            : v;
    }
}
