using DriveInventory.Drive;

namespace DriveInventory.Tests;

/// <summary>
/// Phase 2 operator-guided tests (no motion, no writes to the drive):
/// power on → digital inputs → analog input (+, −, off). E-Stop is in Phase 3 (MotionTests).
/// Every step shows live values; Enter records, S skips. Results are returned as CSV column → value.
/// </summary>
public sealed class HandsOnTests(DriveReader drive, TestConfig cfg, string driveTypeCode)
{
    private readonly Dictionary<string, string?> _r = new();

    public bool IsConverter => cfg.IsConverter(driveTypeCode);

    public Dictionary<string, string?> RunAll()
    {
        _r["supply_type"] = IsConverter ? "converter (mains)" : "inverter (DC bus)";
        Console.WriteLine("\n  Hands-on tests. In each step: press Enter to record / continue, or S to skip the step.");
        Power();
        DigitalInputs();
        Analog();
        return _r;
    }

    /// <summary>
    /// Unattended run (--auto): power is read once (mains contactor / DC bus assumed on); the switch and
    /// potentiometer tests need an operator and are marked SKIPPED (unattended).
    /// </summary>
    public Dictionary<string, string?> RunUnattended()
    {
        var p = cfg.Power;
        _r["supply_type"] = IsConverter ? "converter (mains)" : "inverter (DC bus)";
        double? dc = drive.ReadNumber(p.DcBusIdn);
        double? mains = IsConverter ? drive.ReadNumber(p.MainsPeakIdn) : null;
        _r["dc_bus_V"] = Live.Csv(dc);
        _r["mains_peak_V"] = IsConverter ? Live.Csv(mains) : "";
        _r["test_power"] = dc >= p.DcBusMinV && (!IsConverter || mains >= p.MainsPeakMinV) ? "PASS" : "FAIL";
        Console.WriteLine($"\n  Power (read automatically): DC bus {Live.F(dc)}{(IsConverter ? $", mains peak {Live.F(mains)}" : "")} -> {_r["test_power"]}");
        foreach (var i in cfg.DigitalInputs.Inputs) _r[$"di_{i.Name}_seen_on"] = "";
        _r["test_digital_inputs"] = "SKIPPED (unattended)";
        _r["test_analog"] = "SKIPPED (unattended)";
        return _r;
    }

    // ------------------------------------------------------------------ 1. power

    private bool Power()
    {
        var p = cfg.Power;
        Live.Step("1. Power",
            IsConverter
                ? "Switch ON the MAINS CONTACTOR for this drive."
                : "Switch ON the DC BUS supply (power supply / converter feeding this drive).",
            $"Expected: DC bus >= {p.DcBusMinV} V{(IsConverter ? $", mains peak >= {p.MainsPeakMinV} V" : "")}. Press Enter when it is on.");
        while (true)
        {
            double? dc = null, mains = null;
            var key = Live.Run(() =>
            {
                dc = drive.ReadNumber(p.DcBusIdn);
                if (IsConverter) mains = drive.ReadNumber(p.MainsPeakIdn);
                return $"DC bus {Live.F(dc)}" + (IsConverter ? $"   mains peak {Live.F(mains)}" : "") + "   [Enter = record, S = skip]";
            });
            if (key == LiveKey.Skip) { _r["test_power"] = "SKIPPED"; return false; }

            _r["dc_bus_V"] = Live.Csv(dc);
            _r["mains_peak_V"] = IsConverter ? Live.Csv(mains) : "";
            bool ok = dc >= p.DcBusMinV && (!IsConverter || mains >= p.MainsPeakMinV);
            _r["test_power"] = ok ? "PASS" : "FAIL";
            Console.WriteLine($"  Recorded: DC bus {Live.F(dc)}{(IsConverter ? $", mains peak {Live.F(mains)}" : "")} -> {_r["test_power"]}");
            if (ok) return true;
            if (!Retry()) return false;
        }
    }

    // ------------------------------------------------------------------ 2. digital inputs

    private void DigitalInputs()
    {
        var d = cfg.DigitalInputs;
        var seen = d.Inputs.ToDictionary(i => i.Name, _ => false);
        Live.Step("2. Digital inputs",
            $"Switch each input ({string.Join(", ", d.Inputs.Select(i => i.Name))}) ON at least once, in any order.",
            "The line shows which inputs are ON now and which have been seen ON. Press Enter when done.");
        var key = Live.Run(() =>
        {
            uint? bits = drive.ReadBits(d.Idn);
            var now = new List<string>();
            foreach (var i in d.Inputs)
            {
                bool on = bits.HasValue && ((bits.Value >> i.Bit) & 1) == 1;
                if (on) seen[i.Name] = true;
                now.Add(on ? $"[{i.Name}]" : $" {i.Name} ");
            }
            var missing = d.Inputs.Where(i => !seen[i.Name]).Select(i => i.Name).ToList();
            return $"ON now: {string.Join("", now)}   still to see: {(missing.Count == 0 ? "none - all seen" : string.Join(",", missing))}" +
                   (bits is null ? "   (read error)" : "");
        }, autoStop: null);

        foreach (var i in d.Inputs) _r[$"di_{i.Name}_seen_on"] = seen[i.Name] ? "yes" : "no";
        if (key == LiveKey.Skip) { _r["test_digital_inputs"] = "SKIPPED"; return; }
        var notSeen = d.Inputs.Where(i => !seen[i.Name]).Select(i => i.Name).ToList();
        _r["test_digital_inputs"] = notSeen.Count == 0 ? "PASS" : $"FAIL (not seen: {string.Join(",", notSeen)})";
        Console.WriteLine($"  -> {_r["test_digital_inputs"]}");
    }

    // ------------------------------------------------------------------ 3. analog input

    private void Analog()
    {
        var a = cfg.AnalogInput;
        Live.Step("3. Analog input (potentiometer)", "Three readings: +max, -max, then off.");
        var plus = AnalogStep("a) Polarity switch to +, turn the potentiometer UP to maximum. Press Enter to record.");
        if (plus.skipped) { _r["test_analog"] = "SKIPPED"; return; }
        var minus = AnalogStep("b) Polarity switch to -, potentiometer still at maximum. Press Enter to record.");
        if (minus.skipped) { _r["test_analog"] = "SKIPPED"; return; }
        var zero = AnalogStep("c) Polarity switch OFF. Press Enter to record.");
        if (zero.skipped) { _r["test_analog"] = "SKIPPED"; return; }

        _r["ai_plus_V"] = Live.Csv(plus.v, "F3");
        _r["ai_minus_V"] = Live.Csv(minus.v, "F3");
        _r["ai_zero_V"] = Live.Csv(zero.v, "F3");
        var fails = new List<string>();
        if (!(plus.v >= a.PlusMinV)) fails.Add($"+ below {a.PlusMinV} V");
        if (!(minus.v <= a.MinusMaxV)) fails.Add($"- above {a.MinusMaxV} V");
        if (!(Math.Abs(zero.v ?? 99) <= a.ZeroToleranceV)) fails.Add($"off not within ±{a.ZeroToleranceV} V");
        _r["test_analog"] = fails.Count == 0 ? "PASS" : $"FAIL ({string.Join("; ", fails)})";
        Console.WriteLine($"  Recorded: + {Live.F3(plus.v)}, - {Live.F3(minus.v)}, off {Live.F3(zero.v)} -> {_r["test_analog"]}");
    }

    private (double? v, bool skipped) AnalogStep(string instruction)
    {
        Console.WriteLine($"  {instruction}");
        double? v = null;
        var key = Live.Run(() => { v = drive.ReadNumber(cfg.AnalogInput.Idn); return $"Analog input {Live.F3(v)}   [Enter = record, S = skip]"; });
        return (v, key == LiveKey.Skip);
    }

    // ------------------------------------------------------------------ helpers

    private static bool Retry()
    {
        Console.Write("  Below the expected value. [R]etry or [C]ontinue? ");
        var a = (Console.ReadLine() ?? "").Trim();
        return a.StartsWith("r", StringComparison.OrdinalIgnoreCase);
    }
}
