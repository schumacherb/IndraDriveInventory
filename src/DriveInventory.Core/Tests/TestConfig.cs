using System.Text.Json;
using System.Text.Json.Serialization;

namespace DriveInventory.Tests;

public sealed class TestConfig
{
    public PowerCfg Power { get; set; } = new();
    public DigitalCfg DigitalInputs { get; set; } = new();
    public AnalogCfg AnalogInput { get; set; } = new();
    public MotionCfg Motion { get; set; } = new();

    /// <summary>Drive language written to S-0-0265 before anything is read (0 German, 1 English); -1 = leave it.</summary>
    public int DriveLanguage { get; set; } = 1;

    /// <summary>Set the drive's language as configured. Returns the change, an error text, or null if nothing changed.</summary>
    public string? ApplyLanguage(DriveInventory.Drive.DriveReader drive) =>
        DriveLanguage < 0 ? null : new DriveControl(drive).SetLanguage(DriveLanguage);

    /// <summary>Converter (takes mains, has a mains contactor) vs inverter (fed from a DC bus), by type-code prefix.</summary>
    public bool IsConverter(string driveTypeCode) =>
        Power.ConverterPrefixes.Any(p => driveTypeCode.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    public sealed class PowerCfg
    {
        public string DcBusIdn { get; set; } = "S-0-0380";
        public string MainsPeakIdn { get; set; } = "S-0-1702.0.1";
        public double DcBusMinV { get; set; } = 100;
        public List<string> ConverterPrefixes { get; set; } = ["HCS"];
    }

    public sealed class DigitalCfg
    {
        public string Idn { get; set; } = "P-0-0303";
        public List<InputBit> Inputs { get; set; } = [];
    }

    public sealed class InputBit
    {
        public string Name { get; set; } = "";
        public int Bit { get; set; }
    }

    public sealed class AnalogCfg
    {
        public string Idn { get; set; } = "P-0-0210";
        public double PlusMinV { get; set; } = 9.0;
        public double MinusMaxV { get; set; } = -9.0;
        public double ZeroToleranceV { get; set; } = 0.5;
    }

    public sealed class MotionCfg
    {
        public double JogRpm { get; set; } = 30;
        public double JogSeconds { get; set; } = 3;
        public double RampRadS2 { get; set; } = 1000;
        /// <summary>Easy startup (setting-up mode) acceleration/deceleration, P-0-1461 / P-0-1463.</summary>
        public double SetupModeRampRadS2 { get; set; } = 100;
        public BrakeCheckCfg Brake { get; set; } = new();
        public HomingCfg Homing { get; set; } = new();
        /// <summary>Jog PASS: travel each way within ±this fraction of rpm × 6 × seconds (deg).</summary>
        public double JogTolerance { get; set; } = 0.10;
        public double EnableTimeoutS { get; set; } = 5;
        public double HomingTimeoutS { get; set; } = 30;
        public double BrakeTimeoutS { get; set; } = 30;
        /// <summary>Drive faults cleared (C0500) per drive so the motion tests can go on; a fault that comes back is never cleared twice.</summary>
        public int MaxFaultClears { get; set; } = 2;
        /// <summary>After a fault that interrupted a step (jog, brake check, homing) was cleared, run that step once more.</summary>
        public bool RetryAfterFault { get; set; } = true;
        public string EStopInputIdn { get; set; } = "P-0-0223";
    }

    /// <summary>C2100 settings written to P-0-0548 (both directions and load-from-test are set in P-0-0525).</summary>
    public sealed class BrakeCheckCfg
    {
        public double PositionWindowDeg { get; set; } = 10;
        public double VelocityRpm { get; set; } = 10;
        public double ReleaseMaxMs { get; set; } = 1000;
        public double LockedMs { get; set; } = 1000;
    }

    /// <summary>C0600 settings: S-0-0147 "position at reference point", S-0-0150/S-0-0052 = 0, plus these.</summary>
    public sealed class HomingCfg
    {
        public double VelocityRpm { get; set; } = 10;
        public double AccelerationRadS2 { get; set; } = 1000;
        public double PositionToleranceDeg { get; set; } = 1;
    }

    public static TestConfig Load(string? path = null)
    {
        path ??= Path.Combine(AppContext.BaseDirectory, "config", "tests.json");
        var opts = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
        };
        return JsonSerializer.Deserialize<TestConfig>(File.ReadAllText(path), opts) ?? new TestConfig();
    }

    /// <summary>CSV columns written by the hands-on tests, in order.</summary>
    public IEnumerable<string> Columns()
    {
        yield return "supply_type";
        yield return "power_prep";
        yield return "dc_bus_V";
        yield return "mains_peak_V";
        yield return "test_power";
        foreach (var i in DigitalInputs.Inputs) yield return $"di_{i.Name}_seen_on";
        yield return "test_digital_inputs";
        yield return "ai_plus_V";
        yield return "ai_minus_V";
        yield return "ai_zero_V";
        yield return "test_analog";
    }
}
