using System.Globalization;
using DriveInventory.Drive;

namespace DriveInventory.Tests;

/// <summary>
/// The only place the tool writes drive parameters (Phase 3 motion tests): control values and commands
/// (easy startup, control word, velocity selection, homing, brake check, reset), plus the test setup values the
/// motion tests need (jog velocities, ramps, brake check settings), which are stored in the drive.
/// </summary>
public sealed class DriveControl(DriveReader drive)
{
    /// <summary>Write a 16-bit control/bit-field parameter. Returns the value read back (null if unreadable).</summary>
    public uint? WriteWord(string idn, uint value)
    {
        drive.Connection.Parameter.WriteData((ushort)value, idn);
        return drive.ReadBits(idn);
    }

    /// <summary>Start (true) or clear (false) a command parameter: 3 = set + enable, 0 = cleared.</summary>
    public void Command(string idn, bool on) => drive.Connection.Parameter.WriteData((ushort)(on ? 3 : 0), idn);

    /// <summary>Write a scaled numeric value (e.g. velocity in rpm) and check it was taken.</summary>
    public void WriteNumber(string idn, double value)
    {
        drive.Connection.Parameter.WriteDataAsString(idn, value.ToString("0.####", CultureInfo.InvariantCulture));
        var back = drive.ReadNumber(idn);
        if (back is null || Math.Abs(back.Value - value) > Math.Max(0.01, Math.Abs(value) * 0.001))
            throw new InvalidOperationException($"{idn}: wrote {value}, read back {(back is null ? "n/a" : back.Value.ToString(CultureInfo.InvariantCulture))}");
    }

    /// <summary>Write a text parameter and check it reads back the same. Returns null on success, else the reason.</summary>
    public string? WriteText(string idn, string text)
    {
        try
        {
            drive.Connection.Parameter.WriteDataAsString(idn, text);
            var back = drive.ReadText(idn).Trim();
            return back == text ? null : $"read back \"{back}\"";
        }
        catch (Exception ex) { return ex.Message; }
    }

    /// <summary>Write a list parameter given as space-separated values (same format the drive reads back).</summary>
    public void WriteList(string idn, IReadOnlyList<double> values)
    {
        var text = string.Join(" ", values.Select(v => v.ToString("0.####", CultureInfo.InvariantCulture)));
        drive.Connection.Parameter.WriteDataAsString(idn, text);
        var back = ReadList(idn);
        for (int i = 0; i < values.Count; i++)
            if (back.Count <= i || Math.Abs(back[i] - values[i]) > Math.Max(0.01, Math.Abs(values[i]) * 0.001))
                throw new InvalidOperationException($"{idn}: wrote [{text}], read back [{string.Join(" ", back)}]");
    }

    /// <summary>Numeric elements of a list parameter (unit text ignored).</summary>
    public List<double> ReadList(string idn) =>
        drive.ReadText(idn).Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(t => double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? (double?)v : null)
            .Where(v => v is not null).Select(v => v!.Value).ToList();

    /// <summary>Best effort (used while stopping): returns the error text instead of throwing.</summary>
    public static string? Try(Action a)
    {
        try { a(); return null; }
        catch (Exception ex) { return ex.Message; }
    }
}
