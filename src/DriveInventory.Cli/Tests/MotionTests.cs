using System.Diagnostics;
using DriveInventory.Drive;

namespace DriveInventory.Tests;

/// <summary>
/// Phase 3 motion tests in easy startup mode. THIS WRITES TO THE DRIVE AND MOVES THE AXIS.
/// Sequence (no prompts between steps): setup -> M0 easy startup (C4700) + enable (AF) -> M1 jog forward/back ->
/// M2 holding brake check (C2100, only with a brake) -> M3 drive-controlled homing (C0600, axis left at 0) ->
/// M4 E-Stop (operator presses it; AF must drop out; skipped when unattended).
/// Whatever happens, the velocity command is set to 0, the drive is switched off and easy startup mode is ended.
/// </summary>
public sealed class MotionTests(DriveReader drive, TestConfig cfg, bool isConverter, bool unattended = false)
{
    // Parameters (MPx-20)
    private const string StatusWord = "S-0-0135";      // bits 15/14: 00 not ready, 01 bb, 10 Ab, 11 AF; bit 13 error
    private const string Diag = "S-0-0095";
    private const string DevStatus = "P-0-0115";       // bit 4 Drive Halt acknowledge
    private const string CtrlEasy = "P-0-0120";        // 15 Drive ON, 14 enable, 13 no-halt, 12/11/9/8 op mode
    private const string EasyCmd = "P-0-4085";         // C4700 Activate easy startup mode
    private const string MasterStatus = "P-0-4086";    // bit 8 easy startup active
    private const string DriveCfg = "P-0-4088";        // bit 5 = 1: easy startup does NOT reassign the I/O
    private const string VelCmd = "S-0-0036";
    private const string VelFb = "S-0-0040";
    private const string PosFb = "S-0-0051";
    private const string Modulo = "S-0-0103";
    private const string VelCtrlWord = "P-0-1200";     // 0 = velocity from S-0-0036 (not fixed values)
    private const string HomeCmd = "S-0-0148";         // C0600 Drive-controlled homing
    private const string HomeParam = "S-0-0147";       // bit 0: direction (0 = positive)
    private const string HomeVel = "S-0-0041";
    private const string PosStatus = "S-0-0403";       // bit 0: homed
    private const string BrakeCtrl = "P-0-0525";       // bit 2: holding brake available
    private const string BrakeCmd = "P-0-0541";        // C2100 Holding system check
    private const string BrakeStatus = "P-0-0539";     // bit 1: check successful, 2: release OK, 3: holding torque OK
    private const string BrakeLastOk = "P-0-0549";     // control-section hours at last successful check
    private const string ResetCmd = "S-0-0099";        // C0500 Reset class 1 diagnostics
    private const string FixedVel = "P-0-1206";        // memory of velocity command values (element 1 = +jog, 2 = -jog)
    private const string VelCtrlWord2 = "P-0-1214";    // bit 8 binary selection, 10/9 memory selection, 0/5 motor pot
    private const string Ramp1 = "P-0-1201", Ramp2 = "P-0-1203", Decel1 = "P-0-1211", Decel2 = "P-0-1213";
    private const string BrakeWindow = "P-0-0548.0.0", BrakeVel = "P-0-0548.0.1",
                         BrakeReleaseMax = "P-0-0548.0.2", BrakeLocked = "P-0-0548.0.3";
    private const string HomeAccel = "S-0-0042";
    private const string RefOffset = "S-0-0150";       // reference offset encoder 1
    private const string RefDistance = "S-0-0052";     // reference distance encoder 1
    private const string CancelRef = "S-0-0191";       // C1500 Cancel reference point
    private const string EnterPm = "S-0-0420";         // C0400 Activate parameterization level
    private const string ExitPm = "S-0-0422";          // C0200 Exit parameterization level

    private readonly DriveControl _ctl = new(drive);
    private readonly Dictionary<string, string?> _r = new();
    private readonly List<string> _notes = [];
    private TestConfig.MotionCfg M => cfg.Motion;

    private readonly List<string> _changes = [];
    private bool _easyActive, _enabled, _homeCmd, _brakeCmd, _inPm;
    private uint _cwOn, _cwOff;
    private double _modulo = 360;
    private volatile bool _cancel;

    public static IEnumerable<string> Columns() =>
    [
        "motion_params_set", "easy_startup",
        "jog_expected_deg", "jog_fwd_deg", "jog_rev_deg", "jog_max_rpm", "test_jog",
        "brake_status_word", "brake_check_diag", "test_brake",
        "home_position_deg", "test_homing",
        "estop_state_before", "estop_state_after", "estop_diag_after", "estop_input_after", "estop_dc_bus_V", "test_estop",
        "motion_notes",
    ];

    public Dictionary<string, string?> RunAll()
    {
        Live.Step("Motion tests (easy startup mode)" + (unattended ? " - UNATTENDED" : ""),
            "The tool takes control of this drive and the AXIS WILL TURN: jog forward and back, holding brake check",
            "(if the motor has a brake), homing (axis left at 0)" + (unattended ? "." : ", then E-Stop with the drive enabled."),
            "- Make sure the axis is free to turn, nothing is attached that can be damaged, and keep hands clear.",
            $"- Switch ON the {(isConverter ? "MAINS CONTACTOR" : "DC BUS supply")} and release the E-Stop.",
            "- Press S during a step to stop/skip it. Ctrl+C stops everything (velocity 0, drive off, easy startup ended).");
        if (!unattended)
        {
            Console.Write("  Start the motion tests now? The axis will move. [y/N]: ");
            var ans = (Console.ReadLine() ?? "").Trim();
            if (!ans.StartsWith("y", StringComparison.OrdinalIgnoreCase))
            {
                _r["easy_startup"] = "SKIPPED";
                return _r;
            }
        }

        ConsoleCancelEventHandler onCtrlC = (_, e) => { e.Cancel = true; _cancel = true; };
        Console.CancelKeyPress += onCtrlC;
        try
        {
            if (SetupParameters() && EnterEasyStartup() && Enable())
            {
                Jog();
                if (!_cancel) Brake();
                if (!_cancel) Homing();       // last motion step, so the axis is left at position 0
                if (!_cancel)
                {
                    if (unattended) _r["test_estop"] = "SKIPPED (unattended)";
                    else EStop();
                }
            }
            if (_cancel) _notes.Add("stopped by operator (Ctrl+C)");
        }
        catch (Exception ex)
        {
            _notes.Add("error: " + ex.Message);
            Console.WriteLine($"\n  ERROR: {ex.Message}");
        }
        finally
        {
            SafeStop();
            Console.CancelKeyPress -= onCtrlC;
        }
        _r["motion_params_set"] = _changes.Count == 0 ? "none (already set)" : string.Join("; ", _changes);
        _r["motion_notes"] = string.Join("; ", _notes);
        return _r;
    }

    // ------------------------------------------------------------------ test setup (stored in the drive)

    /// <summary>
    /// Write the values the tests depend on instead of trusting what is in the drive: jog velocities (P-0-1206),
    /// fixed-value selection (P-0-1214), velocity ramps, and the brake check settings (P-0-0525, P-0-0548).
    /// Only values that differ are written; each change is recorded as "IDN old -> new".
    /// P-0-0548 is editable in parameter mode only, so a refused write enters parameter mode (C0400), retries,
    /// and leaves it again (C0200) before easy startup is started.
    /// </summary>
    private bool SetupParameters()
    {
        Live.Step("Setup", "Writing the test settings (jog velocity, ramps, brake check) ...");
        try
        {
            double rpm = Math.Abs(M.JogRpm), ramp = M.RampRadS2;
            var fixedVel = _ctl.ReadList(FixedVel);
            if (fixedVel.Count < 2) throw new InvalidOperationException($"{FixedVel} unreadable");
            if (Math.Abs(fixedVel[0] - rpm) > 0.01 || Math.Abs(fixedVel[1] + rpm) > 0.01)
            {
                var nv = fixedVel.ToList(); nv[0] = rpm; nv[1] = -rpm;
                string old = $"{fixedVel[0]:0.##}/{fixedVel[1]:0.##}";
                WithPm(() => _ctl.WriteList(FixedVel, nv));
                _changes.Add($"{FixedVel}[1/2] {old} -> {rpm:0.##}/{-rpm:0.##} rpm");
            }
            // direct selection of fixed values only; motor potentiometer off (also for easy startup)
            SetWord(VelCtrlWord2, w => w & ~(1u << 0 | 1u << 5 | 1u << 8 | 1u << 9 | 1u << 10));
            foreach (var p in new[] { Ramp1, Ramp2, Decel1, Decel2 }) SetNumber(p, ramp, "rad/s²");

            // homing: position at the reference point when done (S-0-0147 bits 8/7 = 01), offset/distance 0, speed/accel
            var h = M.Homing;
            SetWord(HomeParam, w => (w & ~(3u << 7)) | (1u << 7));
            SetNumber(RefOffset, 0, "deg");
            SetNumber(RefDistance, 0, "deg");
            SetNumber(HomeVel, h.VelocityRpm, "rpm");
            SetNumber(HomeAccel, h.AccelerationRadS2, "rad/s²");

            // brake check: both directions (bits 11-9 = 000), load torque determined during the check (bit 15 = 0)
            if (Bit(drive.ReadBits(BrakeCtrl), 2))
            {
                var b = M.Brake;
                SetWord(BrakeCtrl, w => w & ~(7u << 9 | 1u << 15));
                SetNumber("P-0-0547", 0, "%");      // no nominal load (light wheel); drive then tests with P-0-0540
                SetNumber(BrakeWindow, b.PositionWindowDeg, "deg");
                SetNumber(BrakeVel, b.VelocityRpm, "rpm");
                SetNumber(BrakeReleaseMax, b.ReleaseMaxMs, "ms");
                SetNumber(BrakeLocked, b.LockedMs, "ms");
            }
            Console.WriteLine(_changes.Count == 0 ? "  All test settings already in place." : "  Set: " + string.Join("; ", _changes));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  Could not write the test settings: {ex.Message}");
            SkipAll("test settings not written: " + ex.Message);
            return false;
        }
        finally
        {
            LeavePm();
        }
    }

    private void SetNumber(string idn, double value, string unit)
    {
        var old = drive.ReadNumber(idn);
        if (old is not null && Math.Abs(old.Value - value) <= Math.Max(0.01, Math.Abs(value) * 0.001)) return;
        WithPm(() => _ctl.WriteNumber(idn, value));
        _changes.Add($"{idn} {(old is null ? "?" : old.Value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture))} -> {value:0.###} {unit}");
    }

    private void SetWord(string idn, Func<uint, uint> change)
    {
        var old = drive.ReadBits(idn) ?? throw new InvalidOperationException($"{idn} unreadable");
        var nw = change(old);
        if (nw == old) return;
        uint? back = null;
        WithPm(() =>
        {
            back = _ctl.WriteWord(idn, nw);
            if (back != nw) throw new InvalidOperationException($"{idn}: wrote {Bits(nw)}, read back {Bits(back)}");
        });
        _changes.Add($"{idn} {Bits(old)} -> {Bits(nw)}");
    }

    /// <summary>Run a write; if the drive refuses it, enter parameter mode (C0400) once and retry.</summary>
    private void WithPm(Action write)
    {
        try { write(); return; }
        catch when (!_inPm) { /* probably editable in parameter mode only */ }
        Console.WriteLine("  Entering parameter mode (C0400) for settings that can only be changed there ...");
        _ctl.Command(EnterPm, true);
        Thread.Sleep(2000);
        DriveControl.Try(() => _ctl.Command(EnterPm, false));
        _inPm = true;
        write();
    }

    private void LeavePm()
    {
        if (!_inPm) return;
        Console.WriteLine("  Leaving parameter mode (C0200) ...");
        // The display shows "C0200 ..." while the command is set, even once it has finished, so: give it time
        // (or stop early on a C02xx error), clear it, then check the drive has left C02xx.
        var err = DriveControl.Try(() => _ctl.Command(ExitPm, true));
        bool CmdError() => drive.ReadText(Diag) is var t && t.StartsWith("C02", StringComparison.Ordinal) && !t.StartsWith("C0200", StringComparison.Ordinal);
        WaitFor(CmdError, 5);
        var during = drive.ReadText(Diag);
        DriveControl.Try(() => _ctl.Command(ExitPm, false));
        _inPm = false;
        bool left = WaitFor(() => !drive.ReadText(Diag).StartsWith("C02", StringComparison.Ordinal), 10);
        if (err is not null || !left || CmdError()) _notes.Add($"C0200 exit parameter mode: {err ?? during}");
        Console.WriteLine($"  {drive.ReadText(Diag)}");
    }

    // ------------------------------------------------------------------ easy startup + enable

    private bool EnterEasyStartup()
    {
        Live.Step("M0. Easy startup mode", "Activating easy startup mode (C4700) ...");
        var dcfg = drive.ReadBits(DriveCfg);
        bool ioReassigned = dcfg.HasValue && (dcfg.Value & 0x20) == 0;
        if (ioReassigned)
            _notes.Add("P-0-4088 bit 5 = 0: easy startup reassigns X31 inputs (input 1 = Drive ON)");
        _modulo = drive.ReadNumber(Modulo) is > 0 and var m ? m : 360;

        _easyActive = true;                      // from here on SafeStop clears C4700
        _ctl.Command(EasyCmd, true);
        bool active = WaitFor(() => Bit(drive.ReadBits(MasterStatus), 8), 10);
        if (!active)
        {
            _r["easy_startup"] = $"FAIL ({drive.ReadText(Diag)})";
            Console.WriteLine($"  Easy startup mode did not become active: {drive.ReadText(Diag)}");
            return false;
        }
        _r["easy_startup"] = "OK";
        Console.WriteLine($"  Easy startup mode active. {drive.ReadText(Diag)}");

        // Easy startup ignores S-0-0036 (P-0-0115 bit 3 cleared); motion comes from P-0-1206, selected by P-0-1200.
        _ctl.WriteWord(VelCtrlWord, 0);
        return true;
    }

    private bool Enable()
    {
        _ctl.WriteNumber(VelCmd, 0);

        if (Ready() < 2)
        {
            Console.WriteLine($"  Waiting for power: switch ON the {(isConverter ? "mains contactor" : "DC bus supply")} (release the E-Stop).");
            var waitPower = Stopwatch.StartNew();
            var key = Live.Run(() => $"State {StateName()}   DC bus {Live.F(drive.ReadNumber(cfg.Power.DcBusIdn))}   [S = skip motion tests]",
                autoStop: () => _cancel || Ready() >= 2 || (unattended && waitPower.Elapsed.TotalSeconds > M.EnableTimeoutS));
            if (key == LiveKey.Skip || _cancel || Ready() < 2)
            {
                SkipAll("no power (drive not in Ab)");
                return false;
            }
        }

        uint cw = drive.ReadBits(CtrlEasy) ?? 0x7000;
        _cwOff = (cw | 0x6000u) & ~0x8000u;      // enable + no-halt, Drive ON off, keep the operation-mode bits
        _cwOn = _cwOff | 0x8000u;
        _enabled = true;                         // from here on SafeStop switches Drive ON off
        _ctl.WriteWord(CtrlEasy, _cwOn);
        Console.WriteLine("  Enabling the drive (velocity command 0) ...");
        if (!WaitFor(() => Ready() == 3, M.EnableTimeoutS))
        {
            var why = $"drive did not enable: {StateName()}, {drive.ReadText(Diag)}";
            Console.WriteLine("  " + why);
            SkipAll(why);
            return false;
        }
        Console.WriteLine($"  Drive enabled: {StateName()}, holding at standstill.");
        return true;
    }

    // ------------------------------------------------------------------ M1 jog

    private void Jog()
    {
        double rpm = Math.Abs(M.JogRpm);
        double expected = rpm * 6 * M.JogSeconds;           // rpm * 360 deg / 60 s * seconds
        double lo = expected * (1 - M.JogTolerance), hi = expected * (1 + M.JogTolerance);
        Live.Step("M1. Jog",
            $"The axis turns FORWARD at {rpm:0.#} rpm for {M.JogSeconds:0.#} s, then BACK the same way.",
            $"Expected {expected:0} deg each way; PASS within ±{M.JogTolerance * 100:0}% ({lo:0}-{hi:0} deg). S = stop.");
        var fwd = Move(+rpm, "forward");
        var rev = fwd.stopped || _cancel ? (moved: 0.0, maxRpm: 0.0, stopped: true) : Move(-rpm, "back");

        _r["jog_expected_deg"] = Live.Csv(expected, "F0");
        _r["jog_fwd_deg"] = Live.Csv(fwd.moved, "F0");
        _r["jog_rev_deg"] = Live.Csv(rev.moved, "F0");
        _r["jog_max_rpm"] = Live.Csv(Math.Max(Math.Abs(fwd.maxRpm), Math.Abs(rev.maxRpm)));
        if (fwd.stopped || rev.stopped) { _r["test_jog"] = "SKIPPED (stopped)"; return; }

        var fails = new List<string>();
        if (!(fwd.moved >= lo && fwd.moved <= hi)) fails.Add($"forward {fwd.moved:+0;-0} deg");
        if (!(-rev.moved >= lo && -rev.moved <= hi)) fails.Add($"back {rev.moved:+0;-0} deg");
        _r["test_jog"] = fails.Count == 0 ? "PASS"
            : $"FAIL ({string.Join("; ", fails)}; expected {expected:0} deg ±{M.JogTolerance * 100:0}%)";
        Console.WriteLine($"  Moved {fwd.moved:+0;-0} deg forward, {rev.moved:+0;-0} deg back (expected {expected:0}) -> {_r["test_jog"]}");
    }

    /// <summary>
    /// Select fixed velocity P-0-1206 element 1 (+) or 2 (-) via P-0-1200 for JogSeconds, then deselect (0 = stop on
    /// the deceleration ramp). Returns the unwrapped travel (incl. deceleration) and peak speed.
    /// </summary>
    private (double moved, double maxRpm, bool stopped) Move(double rpm, string label)
    {
        uint select = rpm > 0 ? 1u : 2u;
        double moved = 0, maxRpm = 0;
        double? last = drive.ReadNumber(PosFb);
        void Track()
        {
            var p = drive.ReadNumber(PosFb);
            if (p is not null && last is not null) moved += Unwrap(p.Value - last.Value);
            if (p is not null) last = p;
        }

        var sw = Stopwatch.StartNew();
        var sel = _ctl.WriteWord(VelCtrlWord, select);
        if (sel != select) _notes.Add($"{VelCtrlWord}: wrote {select}, read back {Bits(sel)}");
        LiveKey key;
        try
        {
            key = Live.Run(() =>
            {
                Track();
                var v = drive.ReadNumber(VelFb);
                if (v is not null && Math.Abs(v.Value) > Math.Abs(maxRpm)) maxRpm = v.Value;
                return $"{label,-8} command {rpm:+0.#;-0.#} rpm   actual {Live.F(v, "rpm")}   moved {moved:+0;-0} deg   {StateName()}   [S = stop]";
            }, autoStop: () => _cancel || sw.Elapsed.TotalSeconds >= M.JogSeconds || Ready() != 3, intervalMs: 100);
        }
        finally
        {
            _ctl.WriteWord(VelCtrlWord, 0);
        }
        // follow the deceleration so the travel includes it
        for (int i = 0; i < 10; i++) { Thread.Sleep(100); Track(); }
        if (Ready() != 3) _notes.Add($"drive left AF during jog {label}: {StateName()} {drive.ReadText(Diag)}");
        return (moved, maxRpm, key == LiveKey.Skip || _cancel);
    }

    // ------------------------------------------------------------------ M3 homing (last motion step: axis left at 0)

    private void Homing()
    {
        bool negative = Bit(drive.ReadBits(HomeParam), 0);
        Live.Step("M3. Drive-controlled homing (C0600)",
            $"The axis turns {(negative ? "NEGATIVE" : "POSITIVE")} at {drive.ReadNumber(HomeVel):0.#} rpm until it finds its reference,",
            "then positions to the reference point (0) and stops there. S = stop.");
        if (!EnsureAF()) { _r["test_homing"] = $"SKIPPED (drive not in AF: {StateName()})"; return; }

        // An axis that is already referenced does not home again: clear the reference first (C1500).
        if (Bit(drive.ReadBits(PosStatus), 0))
        {
            Console.WriteLine("  Axis is already referenced - clearing the reference (C1500) ...");
            _ctl.Command(CancelRef, true);
            bool cleared = WaitFor(() => !Bit(drive.ReadBits(PosStatus), 0), 5);
            _ctl.Command(CancelRef, false);
            if (!cleared)
            {
                _r["test_homing"] = $"FAIL (reference not cleared by C1500: {drive.ReadText(Diag)})";
                Console.WriteLine($"  -> {_r["test_homing"]}");
                return;
            }
        }

        var sw = Stopwatch.StartNew();
        bool seenUnhomed = false;
        bool Homed()
        {
            bool h = Bit(drive.ReadBits(PosStatus), 0);
            if (!h) seenUnhomed = true;
            return h && (seenUnhomed || sw.Elapsed.TotalSeconds > 2);   // ignore a stale "homed" right after start
        }
        bool CmdError(string d) => d.StartsWith("C06", StringComparison.Ordinal) && !d.StartsWith("C0600", StringComparison.Ordinal);

        _homeCmd = true;
        _ctl.Command(HomeCmd, true);
        LiveKey key;
        string diag = "";
        bool homed = false;
        try
        {
            key = Live.Run(() =>
            {
                diag = drive.ReadText(Diag);
                return $"Homing ...  position {drive.ReadText(PosFb)}   {Trunc(diag, 40)}   [S = stop]";
            }, autoStop: () => _cancel || (homed = Homed()) || CmdError(drive.ReadText(Diag))
                               || Ready() != 3 || sw.Elapsed.TotalSeconds > M.HomingTimeoutS);
            homed = Bit(drive.ReadBits(PosStatus), 0) && (seenUnhomed || sw.Elapsed.TotalSeconds > 2);
            diag = drive.ReadText(Diag);
            if (homed && key == LiveKey.Enter && !_cancel)
            {
                // let the move to the reference point finish (standstill for 0.5 s) before the command is cleared
                var still = Stopwatch.StartNew();
                WaitFor(() =>
                {
                    if (Math.Abs(drive.ReadNumber(VelFb) ?? 99) > 1) still.Restart();
                    return still.ElapsedMilliseconds >= 500;
                }, 10);
            }
        }
        finally
        {
            _ctl.Command(HomeCmd, false);
            _homeCmd = false;
        }

        if (key == LiveKey.Skip || _cancel) { _r["test_homing"] = "SKIPPED (stopped)"; return; }
        if (!homed)
        {
            string why = sw.Elapsed.TotalSeconds > M.HomingTimeoutS ? $"timeout {M.HomingTimeoutS:0} s" : diag;
            _r["test_homing"] = $"FAIL ({why})";
            Console.WriteLine($"  Homing not completed: {why} -> FAIL");
            return;
        }

        var pos = drive.ReadNumber(PosFb);
        _r["home_position_deg"] = Live.Csv(pos, "F2");
        double err = pos is null ? double.NaN : Math.Abs(Unwrap(pos.Value));   // distance from 0 (modulo-aware)
        _r["test_homing"] = err <= M.Homing.PositionToleranceDeg ? "PASS"
            : $"FAIL (ended at {pos:0.##} deg, not within {M.Homing.PositionToleranceDeg} deg of 0)";
        Console.WriteLine($"  Homed. Position {drive.ReadText(PosFb)} -> {_r["test_homing"]}");
    }

    // ------------------------------------------------------------------ M2 holding brake check

    private void Brake()
    {
        if (!Bit(drive.ReadBits(BrakeCtrl), 2))
        {
            _r["test_brake"] = "SKIPPED (no holding brake configured, P-0-0525 bit 2 = 0)";
            Console.WriteLine($"\n  M2. Holding brake check skipped: {_r["test_brake"]}");
            return;
        }
        Live.Step("M2. Holding brake check (C2100)",
            "The drive releases the brake and turns the motor slightly, then applies the brake and",
            "checks it holds against motor torque. The axis may move a few degrees. S = stop.",
            $"Brake torque {drive.ReadText("P-0-0540")}, nominal load {drive.ReadText("P-0-0547")}, test torque {drive.ReadText("P-0-0545")}.");
        if (!EnsureAF()) { _r["test_brake"] = $"SKIPPED (drive not in AF: {StateName()})"; return; }

        string lastOkBefore = drive.ReadText(BrakeLastOk);
        var sw = Stopwatch.StartNew();
        bool Done()
        {
            if (sw.Elapsed.TotalSeconds < 1.5) return false;
            var d = drive.ReadText(Diag);
            if (d.StartsWith("C21", StringComparison.Ordinal) && !d.StartsWith("C2100", StringComparison.Ordinal)) return true; // C21xx error
            if (!d.StartsWith("C2100", StringComparison.Ordinal)) return true;                                                 // command finished
            return Bit(drive.ReadBits(BrakeStatus), 1) && drive.ReadText(BrakeLastOk) != lastOkBefore;                         // success recorded
        }

        _brakeCmd = true;
        _ctl.Command(BrakeCmd, true);
        LiveKey key;
        string diag;
        uint? status;
        try
        {
            key = Live.Run(() => $"Brake check ...  {Trunc(drive.ReadText(Diag), 45)}   status {Bits(drive.ReadBits(BrakeStatus))}   [S = stop]",
                autoStop: () => _cancel || Done() || sw.Elapsed.TotalSeconds > M.BrakeTimeoutS);
            diag = drive.ReadText(Diag);
            status = drive.ReadBits(BrakeStatus);
        }
        finally
        {
            _ctl.Command(BrakeCmd, false);
            _brakeCmd = false;
        }

        _r["brake_status_word"] = Bits(status);
        _r["brake_check_diag"] = diag;
        if (key == LiveKey.Skip || _cancel) { _r["test_brake"] = "SKIPPED (stopped)"; return; }
        bool ok = Bit(status, 1);
        _r["test_brake"] = ok ? "PASS"
            : $"FAIL ({(sw.Elapsed.TotalSeconds > M.BrakeTimeoutS ? $"timeout {M.BrakeTimeoutS:0} s; " : "")}{diag})";
        Console.WriteLine($"  Brake status {Bits(status)} (bit 1 = check OK, 2 = release OK, 3 = holding torque OK), {diag} -> {_r["test_brake"]}");
    }

    // ------------------------------------------------------------------ M4 E-Stop

    private void EStop()
    {
        Live.Step("M4. E-Stop",
            "The drive is enabled and holding the axis at standstill.",
            "Press the E-STOP now. The tool records automatically when the drive drops out of operation (AF).",
            "If you pressed it and nothing happens, press Enter. S = skip.");
        if (!EnsureAF()) { _r["test_estop"] = $"SKIPPED (drive not in AF: {StateName()})"; return; }

        string before = StateName();
        _r["estop_state_before"] = before;
        var key = Live.Run(() =>
                $"{StateName()}   DC bus {Live.F(drive.ReadNumber(cfg.Power.DcBusIdn))}   E-Stop input {drive.ReadText(M.EStopInputIdn)}   [waiting for E-Stop; S = skip]",
            autoStop: () => _cancel || Ready() != 3);
        if (key == LiveKey.Skip || _cancel) { _r["test_estop"] = "SKIPPED"; return; }

        int readyAfter = Ready();
        // Switch Drive ON off at once so the drive cannot restart when the power comes back.
        DriveControl.Try(() => _ctl.WriteWord(CtrlEasy, _cwOff));
        Thread.Sleep(500);
        string after = StateName();
        _r["estop_state_after"] = after;
        _r["estop_diag_after"] = drive.ReadText(Diag);
        _r["estop_input_after"] = drive.ReadText(M.EStopInputIdn);
        _r["estop_dc_bus_V"] = Live.Csv(drive.ReadNumber(cfg.Power.DcBusIdn));
        _r["test_estop"] = readyAfter != 3 ? $"PASS ({before} -> {after})" : "FAIL (drive stayed in operation)";
        Console.WriteLine($"  {before} -> {after}, {_r["estop_diag_after"]} -> {_r["test_estop"]}");
        Console.WriteLine("  Release the E-Stop.");
    }

    // ------------------------------------------------------------------ stop / cleanup

    private void SafeStop()
    {
        if (!_easyActive) return;
        Console.WriteLine("\n  Stopping: velocity 0, drive off, ending easy startup mode ...");
        var errs = new List<string?>
        {
            DriveControl.Try(() => _ctl.WriteWord(VelCtrlWord, 0)),
            DriveControl.Try(() => _ctl.WriteNumber(VelCmd, 0)),
            _homeCmd ? DriveControl.Try(() => _ctl.Command(HomeCmd, false)) : null,
            _brakeCmd ? DriveControl.Try(() => _ctl.Command(BrakeCmd, false)) : null,
            _enabled ? DriveControl.Try(() => _ctl.WriteWord(CtrlEasy, _cwOff)) : null,
        };
        if (_enabled) WaitFor(() => Ready() != 3, 3);

        // A drive error after the E-Stop (e.g. undervoltage) is cleared with C0500 once the operator has released it.
        if (Bit(drive.ReadBits(StatusWord), 13))
        {
            var fault = drive.ReadText(Diag);
            Console.WriteLine($"  The drive shows an error: {fault}");
            if (unattended) _notes.Add($"drive error cleared (C0500): {fault}");
            if (unattended || AskYes("  Release the E-Stop, then clear the drive error now (C0500 reset)? [Y/n]: ", true))
            {
                errs.Add(DriveControl.Try(() => _ctl.Command(ResetCmd, true)));
                Thread.Sleep(1000);
                errs.Add(DriveControl.Try(() => _ctl.Command(ResetCmd, false)));
                Console.WriteLine($"  Diagnosis now: {drive.ReadText(Diag)}");
            }
        }

        errs.Add(DriveControl.Try(() => _ctl.Command(EasyCmd, false)));
        bool ended = WaitFor(() => !Bit(drive.ReadBits(MasterStatus), 8), 10);
        _easyActive = !ended;
        foreach (var e in errs.Where(e => e is not null)) _notes.Add("stop: " + e);
        if (!ended) _notes.Add("easy startup mode still active - check the drive");
        Console.WriteLine(ended
            ? $"  Easy startup mode ended. {drive.ReadText(Diag)}"
            : "  WARNING: easy startup mode did not end - check the drive (panel or IndraWorks).");
    }

    // ------------------------------------------------------------------ helpers

    private bool EnsureAF()
    {
        if (Ready() == 3) return true;
        DriveControl.Try(() => _ctl.WriteWord(VelCtrlWord, 0));
        DriveControl.Try(() => _ctl.WriteWord(CtrlEasy, _cwOff));
        Thread.Sleep(200);
        DriveControl.Try(() => _ctl.WriteWord(CtrlEasy, _cwOn));
        return WaitFor(() => Ready() == 3, M.EnableTimeoutS);
    }

    private void SkipAll(string why)
    {
        foreach (var t in new[] { "test_jog", "test_homing", "test_brake", "test_estop" })
            _r.TryAdd(t, $"SKIPPED ({why})");
        _notes.Add(why);
    }

    /// <summary>Ready-for-operation bits of S-0-0135: 0 not ready, 1 bb, 2 Ab, 3 AF; -1 unreadable.</summary>
    private int Ready() => drive.ReadBits(StatusWord) is { } b ? (int)((b >> 14) & 3) : -1;

    private string StateName()
    {
        var b = drive.ReadBits(StatusWord);
        if (b is null) return "state n/a";
        int ready = (int)((b.Value >> 14) & 3);
        string s = ready switch { 0 => "not ready", 1 => "bb", 2 => "Ab", _ => Bit(drive.ReadBits(DevStatus), 4) ? "AH" : "AF" };
        return Bit(b, 13) ? s + " +ERROR" : s;
    }

    private double Unwrap(double d)
    {
        if (d > _modulo / 2) d -= _modulo;
        else if (d < -_modulo / 2) d += _modulo;
        return d;
    }

    private bool WaitFor(Func<bool> cond, double seconds)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < seconds)
        {
            if (cond()) return true;
            if (_cancel) return false;
            Thread.Sleep(200);
        }
        return cond();
    }

    private static bool Bit(uint? v, int n) => v.HasValue && ((v.Value >> n) & 1) == 1;

    private static string Bits(uint? v) => v is null ? "n/a" : "0b" + Convert.ToString(v.Value & 0xFFFF, 2).PadLeft(8, '0');

    private static string Trunc(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "…";

    private static bool AskYes(string prompt, bool defaultYes)
    {
        Console.Write(prompt);
        var a = (Console.ReadLine() ?? "").Trim();
        if (a.Length == 0) return defaultYes;
        return a.StartsWith("y", StringComparison.OrdinalIgnoreCase);
    }
}
