using DriveInventory.Tests;

namespace DriveInventory.Drive;

/// <summary>The asset ID stored on the drive itself, in S-0-1302.0.3.</summary>
public static class DriveAssetId
{
    public const string Idn = "S-0-1302.0.3";   // Application type: free text, stored, no effect on function
    public const int MaxBytes = 40;

    /// <summary>Asset ID stored on the drive, or null if unset ("default"), empty or unreadable.</summary>
    public static string? Read(DriveReader drive)
    {
        var p = drive.Read(Idn);
        var v = p.Error is null ? p.Value?.Trim() : null;
        return string.IsNullOrEmpty(v) || v.Equals("default", StringComparison.OrdinalIgnoreCase) ? null : v;
    }

    /// <summary>
    /// Write the asset ID to the drive (operator-entered or accepted ID that differs from the drive).
    /// A failure is shown and added to <paramref name="notes"/>; it does not throw.
    /// </summary>
    public static void Store(DriveReader drive, string tag, List<string> notes, IOperator op)
    {
        if (System.Text.Encoding.UTF8.GetByteCount(tag) > MaxBytes)
        {
            notes.Add($"asset ID not stored on drive: longer than {MaxBytes} bytes");
            op.WriteLine($"     Not stored on the drive: longer than {MaxBytes} bytes (CSV only).");
            return;
        }
        var err = new DriveControl(drive).WriteText(Idn, tag);
        if (err is null) op.WriteLine($"     Stored on the drive ({Idn}).");
        else
        {
            notes.Add($"asset ID not stored on drive: {err}");
            op.WriteLine($"     Could not store it on the drive: {err}");
        }
    }
}
