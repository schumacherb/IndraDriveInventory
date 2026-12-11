using System.Text.Json;
using EAL.EALConnection;

namespace DriveInventory.Drive;

public sealed record IdentityField(string Column, string Idn, string? Format);

public sealed record ParamValue(string Idn, string? Name, string? Value, string? Unit, string? Error);

/// <summary>
/// Read access to one drive over S/IP via EAL. Never writes and never calls Initialize().
/// The only writes in the tool go through <see cref="DriveInventory.Tests.DriveControl"/> (Phase 3 motion tests).
/// </summary>
public sealed class DriveReader : IDisposable
{
    private readonly EALConnection _conn = new();

    public string Ip { get; }

    /// <summary>The open connection, for DriveControl (Phase 3 writes) only.</summary>
    internal EALConnection Connection => _conn;

    public DriveReader(string ip)
    {
        Ip = ip;
        _conn.Connect(ip);
    }

    public bool IsConnected => _conn.IsConnected;

    public ParamValue Read(string idn)
    {
        string? name = null, unit = null;
        try { name = _conn.Parameter.ReadName(idn); } catch { /* name is optional */ }
        try { unit = _conn.Parameter.ReadUnit(idn); } catch { /* unit is optional */ }
        try
        {
            var value = _conn.Parameter.ReadDataAsString(idn);
            unit = unit?.Trim();
            if (string.IsNullOrEmpty(unit) || unit == "--") unit = null;   // "--" = no unit
            return new ParamValue(idn, name, value?.Trim(), unit, null);
        }
        catch (Exception ex)
        {
            return new ParamValue(idn, name, null, null, ex.Message);
        }
    }

    /// <summary>Convenience values EAL exposes on ISystem. Each is optional; failures are returned as text.</summary>
    public IEnumerable<(string Label, string Value)> SystemInfo()
    {
        var sys = _conn.System;
        yield return ("Name", Try(() => sys.GetName()));
        yield return ("Serial number", Try(() => sys.GetSerialNumber()));
        // GetHardwareDetails / GetCurrentMode / core versions throw NotImplemented on IndraDrive (MPx-20), so they are omitted.
        yield return ("Operating hours", Try(() => sys.GetOperationHours().ToString()));
        yield return ("IP / mask / gateway", Try(() => string.Join(" / ", sys.GetIPSuite())));
        yield return ("MAC", Try(() => sys.GetMacAddress()));
        yield return ("Displayed diagnosis", Try(() => DescribeDiagnosis(sys.GetDisplayedDiagnosis())));
    }

    /// <summary>Drive operating-hour parameters are in seconds; show hours alongside.</summary>
    public static string WithHours(ParamValue p) =>
        p.Unit == "s" && double.TryParse(p.Value, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var s)
            ? $"{p.Value} s  (= {s / 3600:F1} h)"
            : $"{p.Value}{(p.Unit is null ? "" : " " + p.Unit)}";

    /// <summary>All IDNs the drive reports in S-0-0017 (IDN list of all operation data), as "S-0-0040.0.0" strings.</summary>
    public List<string> AllIdns()
    {
        var raw = _conn.Parameter.ReadData("S-0-0017");
        var list = new List<string>();
        switch (raw)
        {
            case string s:
                list.AddRange(s.Split([' ', ',', ';', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries));
                break;
            case System.Collections.IEnumerable e:
                foreach (var item in e) list.Add(_conn.GetStringIdn(Convert.ToInt64(item)));
                break;
            default:
                throw new InvalidOperationException($"Unexpected S-0-0017 data type {raw?.GetType().Name ?? "null"}");
        }
        return list;
    }

    /// <summary>Scaled numeric value (e.g. "8.1 V" -> 8.1), or null if unreadable / not numeric.</summary>
    public double? ReadNumber(string idn)
    {
        try
        {
            var s = _conn.Parameter.ReadDataAsString(idn)?.Trim().Split(' ')[0];
            return double.TryParse(s, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : null;
        }
        catch { return null; }
    }

    /// <summary>Bit-field value ("0b0000.0101", "0x05" or "5"), or null if unreadable.</summary>
    public uint? ReadBits(string idn)
    {
        try { return ParseBits(_conn.Parameter.ReadDataAsString(idn)); }
        catch { return null; }
    }

    public static uint? ParseBits(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim().Split(' ')[0].Replace(".", "");
        try
        {
            if (s.StartsWith("0b", StringComparison.OrdinalIgnoreCase)) return Convert.ToUInt32(s[2..], 2);
            if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) return Convert.ToUInt32(s[2..], 16);
            return uint.TryParse(s, out var u) ? u : null;
        }
        catch { return null; }
    }

    public string ReadText(string idn)
    {
        try { return _conn.Parameter.ReadDataAsString(idn)?.Trim() ?? ""; }
        catch (Exception ex) { return $"(error: {ex.Message})"; }
    }

    public string NameOnly(string idn)
    {
        try { return _conn.Parameter.ReadName(idn) ?? ""; } catch { return ""; }
    }

    public static List<IdentityField> LoadFields(string? path = null)
    {
        path ??= Path.Combine(AppContext.BaseDirectory, "config", "identity_fields.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.GetProperty("fields").EnumerateArray()
            .Select(e => new IdentityField(
                e.GetProperty("column").GetString()!,
                e.GetProperty("idn").GetString()!,
                e.TryGetProperty("format", out var f) ? f.GetString() : null))
            .ToList();
    }

    /// <summary>Value as it goes into the CSV: hours converted, units stripped for numbers.</summary>
    public static string CsvValue(IdentityField f, ParamValue p)
    {
        if (p.Error is not null) return "";
        var v = p.Value ?? "";
        var num = v.Split(' ')[0];
        bool isNum = double.TryParse(num, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var d);
        return f.Format switch
        {
            "hours" when isNum => (d / 3600).ToString("F1", System.Globalization.CultureInfo.InvariantCulture),
            "number" when isNum => num,
            _ => v,
        };
    }

    private static string DescribeDiagnosis(object? d)
    {
        if (d is EAL.Structures.Diagnosis diag)
            return $"0x{diag.number:X8} {diag.text?.Trim()} (state {diag.state})";
        return d?.ToString() ?? "";
    }

    private static string Try(Func<string?> f)
    {
        try { return f() ?? ""; }
        catch (Exception ex) { return $"(n/a: {ex.Message})"; }
    }

    public void Dispose()
    {
        try { _conn.Disconnect(); } catch { /* ignore */ }
        _conn.Dispose();
    }
}
