using System.Text;

namespace DriveInventory.Report;

/// <summary>
/// Appends rows to a CSV. If the existing file has a different header (field list changed), it is renamed to
/// name_yyyyMMdd_HHmmss.csv and a new file with the same name is started, so column layouts are never mixed and the
/// current results are always in the same file. If the old file cannot be renamed (e.g. open in Excel), the new rows
/// go to name_yyyyMMdd_HHmmss.csv instead.
/// </summary>
public sealed class CsvLog
{
    public const string DefaultFileName = "inventory_results.csv";

    public static string DefaultPath => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "DriveInventory", "results", DefaultFileName);

    /// <summary>
    /// The CSV to append to. The argument (--out) may be a file ("D:\runs\week1.csv") or a folder ("D:\runs", "D:\runs\"):
    /// an existing folder, a trailing \ or a name without an extension means a folder, and the default file name
    /// is used inside it. Environment variables (%USERPROFILE%) are expanded; relative paths are from the current folder.
    /// Null or empty: <see cref="DefaultPath"/>.
    /// </summary>
    public static string ResolvePath(string? arg)
    {
        if (string.IsNullOrWhiteSpace(arg)) return DefaultPath;
        var p = Environment.ExpandEnvironmentVariables(arg.Trim().Trim('"'));
        bool isFolder = p.EndsWith('\\') || p.EndsWith('/') || Directory.Exists(p) || !System.IO.Path.HasExtension(p);
        return System.IO.Path.GetFullPath(isFolder ? System.IO.Path.Combine(p, DefaultFileName) : p);
    }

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
                var stamped = System.IO.Path.Combine(dir, $"{name}_{DateTime.Now:yyyyMMdd_HHmmss}.csv");
                for (int n = 2; File.Exists(stamped); n++)
                    stamped = System.IO.Path.Combine(dir, $"{name}_{DateTime.Now:yyyyMMdd_HHmmss}_{n}.csv");
                try
                {
                    File.Move(path, stamped);
                    _op.WriteLine($"Note: column layout changed; earlier results moved to {stamped}, starting a new {path}");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    path = stamped;
                    _op.WriteLine($"Note: column layout changed and the old file could not be renamed ({ex.Message}); writing to new file {path}");
                }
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
