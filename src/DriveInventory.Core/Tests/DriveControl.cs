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

    // ---------------------------------------------------------------- drive state helpers

    private const string DevStatus = "P-0-0115", Diag = "S-0-0095", StatusWord = "P-0-0115";   // see HasFault
    private const string ExitPm = "S-0-0422", ResetCmd = "S-0-0099", Language = "S-0-0265";

    /// <summary>P-0-0115 bits 1-0 = 11: the drive is in operating mode (A0051 / easy startup).
    /// Seen on the bench: 01 in parameter mode, 00 in Sercos NRT mode (A0008).</summary>
    public bool InOperatingMode() => drive.ReadBits(DevStatus) is uint b && (b & 3) == 3;

    /// <summary>
    /// The drive has an error: P-0-0115 bit 13, or the diagnosis is an F-code. P-0-0115 is used instead of S-0-0135
    /// (same bits 15-13) because on KSM with Sercos master communication S-0-0135 stays 0 without a master.
    /// </summary>
    public bool HasFault() =>
        (drive.ReadBits(StatusWord) is uint b && ((b >> 13) & 1) == 1) || IsFaultText(drive.ReadText(Diag));

    /// <summary>"F2174 Loss of ..." -> true: an F followed by 4 digits.</summary>
    public static bool IsFaultText(string diag) =>
        diag.Length >= 5 && diag[0] == 'F' && diag.Skip(1).Take(4).All(char.IsAsciiDigit);

    /// <summary>
    /// Switch to operating mode with C0200 (exit parameter mode) if the drive is not in it. Returns what was done
    /// ("" if already in operating mode); the text starts with "FAIL" if the drive did not get there.
    /// </summary>
    public string EnsureOperatingMode(int timeoutS = 10)
    {
        if (InOperatingMode()) return "";
        string before = drive.ReadText(Diag);
        var err = Try(() => Command(ExitPm, true));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < timeoutS && !InOperatingMode())
        {
            var d = drive.ReadText(Diag);
            if (d.StartsWith("C02", StringComparison.Ordinal) && !d.StartsWith("C0200", StringComparison.Ordinal)) break; // C02xx error
            Thread.Sleep(200);
        }
        string during = drive.ReadText(Diag);
        Try(() => Command(ExitPm, false));
        Thread.Sleep(300);
        return InOperatingMode()
            ? $"C0200 to operating mode (was: {before})"
            : $"FAIL: not in operating mode after C0200 ({err ?? during})";
    }

    /// <summary>C0500 reset of the drive error. Returns "" if there was none, else what was cleared (or not).</summary>
    public string ClearFault()
    {
        if (!HasFault()) return "";
        string fault = drive.ReadText(Diag);
        var err = Try(() => Command(ResetCmd, true));
        Thread.Sleep(1000);
        err = Try(() => Command(ResetCmd, false)) ?? err;
        for (int i = 0; i < 15 && HasFault(); i++) Thread.Sleep(200);
        return HasFault() ? $"FAIL: {fault} not cleared by C0500{(err is null ? "" : " (" + err + ")")}" : $"cleared {fault} (C0500)";
    }

    /// <summary>
    /// Set the drive's language (S-0-0265: 0 German, 1 English) so diagnosis texts are the same on every drive.
    /// Returns null if it was already set, "S-0-0265 old -> new" if changed, or "S-0-0265: error" on failure.
    /// </summary>
    public string? SetLanguage(int language)
    {
        var old = drive.ReadNumber(Language);
        if (old == language) return null;
        var err = Try(() => WriteNumber(Language, language));
        return err is null ? $"{Language} {old?.ToString(CultureInfo.InvariantCulture) ?? "?"} -> {language}" : $"{Language}: {err}";
    }

    /// <summary>Best effort (used while stopping): returns the error text instead of throwing.</summary>
    public static string? Try(Action a)
    {
        try { a(); return null; }
        catch (Exception ex) { return ex.Message; }
    }
}
