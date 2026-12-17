namespace DriveInventory.Inventory;

/// <summary>Settings for one inventory run. The defaults are a full interactive run.</summary>
public sealed record InventoryOptions
{
    /// <summary>Unattended run: one safety confirmation for the batch, then no questions; operator-only tests are skipped.</summary>
    public bool Auto { get; init; }

    /// <summary>Recorded in the CSV. Null: "auto" in an unattended run, otherwise the operator is asked.</summary>
    public string? OperatorName { get; init; }

    /// <summary>Change IP addresses without asking. An unattended run only changes them if this is set.</summary>
    public bool AssumeYes { get; init; }

    public bool SkipIp { get; init; }
    public bool SkipTests { get; init; }
    public bool SkipMotion { get; init; }

    /// <summary>Gateway to set on the drives. Null: the adapter's, or else the last host address.</summary>
    public string? Gateway { get; init; }

    public int BrowseTimeoutMs { get; init; } = 2000;

    /// <summary>
    /// Number of drives that should answer, or null. If fewer are found, an interactive run offers to browse again;
    /// an unattended run warns and notes it in every row.
    /// </summary>
    public int? ExpectedDrives { get; init; }

    /// <summary>CSV file or folder, see CsvLog.ResolvePath. Null: CsvLog.DefaultPath.</summary>
    public string? Output { get; init; }

    /// <summary>Version of the program doing the run, recorded in the CSV as tool_version.</summary>
    public string ToolVersion { get; init; } =
        typeof(InventoryOptions).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    // Settings files; null = the ones in config\ next to the program.
    public string? FieldsPath { get; init; }
    public string? TestsPath { get; init; }
    public string? IpRulesPath { get; init; }
}

/// <summary>
/// Outcome of an inventory run. Completed is false if it ended before any drive was processed
/// (no drives found, or the operator declined); CsvPath is then null.
/// </summary>
public sealed record InventoryResult(bool Completed, int DrivesOk, int DrivesFound, string? CsvPath)
{
    public bool AllOk => Completed && DrivesOk == DrivesFound;
}
