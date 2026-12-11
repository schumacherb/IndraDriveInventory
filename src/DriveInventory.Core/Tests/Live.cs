namespace DriveInventory.Tests;

/// <summary>Number formatting for live values and CSV cells. The live status line itself is IOperator.Live.</summary>
public static class Live
{
    public static string F(double? v, string unit = "V") => v is null ? "n/a" : $"{v.Value:F1} {unit}";
    public static string F3(double? v) => v is null ? "n/a" : $"{v.Value:+0.000;-0.000;0.000} V";
    public static string Csv(double? v, string fmt = "F1") =>
        v?.ToString(fmt, System.Globalization.CultureInfo.InvariantCulture) ?? "";
}
