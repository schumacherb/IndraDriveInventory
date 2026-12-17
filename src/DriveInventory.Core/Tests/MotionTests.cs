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
public sealed class MotionTests(DriveReader drive, TestConfig cfg, bool isConverter, IOperator op, bool unattended = false)
{
    // Parameters (MPx-20)
    // Drive state is read from P-0-0115, not S-0-0135: both have bits 15/14 (00 not ready, 01 bb, 10 Ab, 11 AF) and
    // bit 13 (error), but on drives with Sercos master communication (KSM) S-0-0135 stays 0 without a master.
    private const string StatusWord = "P-0-0115";
    private const string Diag = "S-0-0095";
    private const string DevStatus = "P-0-0115";       // bit 4 Drive Halt acknowledge
    private const string CtrlEasy = "P-0-0120";        // 15 Drive ON, 14 enable, 13 no-halt, 12/11/9/8 op mode
    private const string EasyCmd = "P-0-4085";         // C4700 Activate easy startup mode
    private const string MasterStatus = "P-0-4086";    // bit 8 easy startup active
    private const string DriveCfg = "P-0-4088";        // bit 5 = 1: easy startup does NOT reassign the I/O
    private const string VelFb = "S-0-0040";
    private const string PosFb = "S-0-0051";
    private const string Modulo = "S-0-0103";
    private const string VelCtrlWord = "P-0-1200";     // 0 = velocity from S-0-0036 (not fixed values)
    private const string HomeCmd = "S-0-0148";         // C0600 Drive-controlled homing
    private const string HomeParam = "S-0-0147";       // bit 0: direction (0 = positive)
    private const uint HomeParamValue = 0b0000_0000_1010_0100;   // S-0-0147 written by the setup (bit 0 kept), see SetupParameters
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
    private const string SetupRamp = "P-0-1461", SetupDecel = "P-0-1463";   // PLC/setting-up mode ramp / deceleration
    private const string AbsPosCtrl = "S-0-0448";      // Set absolute position control; bit 7 = homing with absolute encoder
    private const string BrakeWindow = "P-0-0548.0.0", BrakeVel = "P-0-0548.0.1",
                         BrakeReleaseMax = "P-0-0548.0.2", BrakeLocked = "P-0-0548.0.3";
    private const string HomeAccel = "S-0-0042";
    private const string RefOffset = "S-0-0150";       // reference offset encoder 1
    private const string RefDistance = "S-0-0052";     // reference distance encoder 1
    private const string CancelRef = "S-0-0191";       // C1500 Cancel reference point
    private const string EnterPm = "S-0-0420";         // C0400 Activate parameterization level
    private const string ExitPm = "S-0-0422";          // C0200 Exit parameterization level
    private const string ErrorMemory = "P-0-0192";     // error memory: diagnosis numbers of the last 50 errors, newest first
    private const string ErrorMemoryTime = "P-0-0193"; // error memory: control-section time of each entry (s)

    private readonly DriveControl _ctl = new(drive);
    private readonly Dictionary<string, string?> _r = new();
    private readonly List<string> _notes = [];
    private TestConfig.MotionCfg M => cfg.Motion;

    private readonly List<string> _changes = [];
    private bool _easyActive, _enabled, _homeCmd, _brakeCmd, _inPm;
    private uint _cwOn, _cwOff;
    private double _modulo = 360;
    private volatile bool _cancel;

    // Drive faults met during the tests (recorded in motion_faults). A fault is cleared (C0500) and the tests go on,
    // unless the same fault comes back, MaxFaultClears is used up, or the operator says no; then _faultStop.
    private readonly List<string> _faults = [];
    private readonly HashSet<string> _faultCodes = [];
    private int _faultClears, _stepFaults;   // _stepFaults: faults that interrupted a step (CheckFault)
    private bool _faultStop, _estopDropped;
    private string _lastFault = "";

    public static IEnumerable<string> Columns() =>
    [
        "motion_params_set", "easy_startup",
        "jog_expected_deg", "jog_fwd_deg", "jog_rev_deg", "jog_max_rpm", "test_jog",
        "brake_status_word", "brake_check_diag", "brake_check_s", "brake_max_move_deg", "test_brake",
        "home_position_deg", "test_homing",
        "estop_state_before", "estop_state_after", "estop_diag_after", "estop_input_after", "estop_dc_bus_V", "test_estop",
        "motion_faults", "motion_notes",
    ];

    public Dictionary<string, string?> RunAll()
    {
        op.Step("Motion tests (easy startup mode)" + (unattended ? " - UNATTENDED" : ""),
            "The tool takes control of this drive and the AXIS WILL TURN: jog forward and back, holding brake check",
            "(if the motor has a brake), homing (axis left at 0)" + (unattended ? "." : ", then E-Stop with the drive enabled."),
            "- Make sure the axis is free to turn, nothing is attached that can be damaged, and keep hands clear.",
            $"- Switch ON the {(isConverter ? "MAINS CONTACTOR" : "DC BUS supply")} and release the E-Stop.",
            "- Press S during a step to stop/skip it. Ctrl+C stops everything (velocity 0, drive off, easy startup ended).");
        if (!unattended)
        {
            if (!op.Confirm("  Start the motion tests now? The axis will move. [y/N]: ", defaultYes: false))
            {
                _r["easy_startup"] = "SKIPPED";
                return _r;
            }
        }

        var stopRequest = op.OnStopRequest(() => _cancel = true);   // Ctrl+C in the console
        var errorMemoryBefore = ReadErrorMemory();
        try
        {
            if (SetupParameters() && EnterEasyStartup() && Enable())
            {
                RunStep("test_jog", Jog);
                if (Go()) RunStep("test_brake", Brake);
                if (Go()) RunStep("test_homing", Homing);       // last motion step, so the axis is left at position 0
                if (Go())
                {
                    if (unattended) _r["test_estop"] = "SKIPPED (unattended)";
                    else EStop();
                }
                if (_faultStop) SkipAll($"drive fault: {_lastFault}");
            }
            if (_cancel) _notes.Add("stopped by operator (Ctrl+C)");
        }
        catch (Exception ex)
        {
            _notes.Add("error: " + ex.Message);
            op.WriteLine($"\n  ERROR: {ex.Message}");
        }
        finally
        {
            SafeStop();
            stopRequest.Dispose();
        }
        AddLoggedFaults(errorMemoryBefore, ReadErrorMemory());
        _r["motion_params_set"] = _changes.Count == 0 ? "none (already set)" : string.Join("; ", _changes);
        _r["motion_faults"] = string.Join("; ", _faults);
        _r["motion_notes"] = string.Join("; ", _notes);
        return _r;
    }

    private bool Go() => !_cancel && !_faultStop;

    /// <summary>
    /// Run a test step. If a drive fault interrupted it and was cleared, run the step once more (RetryAfterFault);
    /// the result then says it was repeated and what the first attempt gave.
    /// </summary>
    private void RunStep(string resultKey, Action step)
    {
        int faultsBefore = _stepFaults;
        step();
        if (!M.RetryAfterFault || _stepFaults == faultsBefore || !Go()) return;
        var first = _r.GetValueOrDefault(resultKey);
        op.WriteLine("\n  The fault was cleared; repeating this step once.");
        step();
        _r[resultKey] = $"{_r.GetValueOrDefault(resultKey)} (repeated after a drive fault; first attempt: {first})";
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
        op.Step("Setup", "Writing the test settings (jog velocity, ramps, brake check) ...");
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
            // Easy startup (setting-up mode) ramps with these; found at 2 rad/s² on an HCS02, too slow for the jog test.
            foreach (var p in new[] { SetupRamp, SetupDecel }) SetNumber(p, M.SetupModeRampRadS2, "rad/s²");

            // homing: the whole S-0-0147 word is written, only the direction (bit 0) is kept from the drive, so no
            // leftover option (home switch, travel range limit switch, positive stop, encoder 2) changes the test:
            //   bit 1 = 0 switch positive edge (unused: switch not evaluated), bit 2 = 1 switch at drive, bit 3 = 0 motor encoder, bit 4 = 0,
            //   bit 5 = 1 home switch NOT evaluated (the trainers have none; an HCS02 timed out waiting for it),
            //   bit 6 = 0 reference mark evaluated, bits 8/7 = 01 position to the reference point,
            //   bit 9 = 0 no travel range limit switch, bit 10 = 0 no positive stop, bit 11 = 0 SMO homed in C0600.
            // Then offset/distance 0, speed/accel.
            var h = M.Homing;
            SetWord(HomeParam, w => HomeParamValue | (w & 1u));
            // S-0-0448 bit 7: allow drive-controlled homing with an absolute encoder (else C0604, seen on KSM).
            SetWord(AbsPosCtrl, w => w | (1u << 7));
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
            op.WriteLine(_changes.Count == 0 ? "  All test settings already in place." : "  Set: " + string.Join("; ", _changes));
            return true;
        }
        catch (Exception ex)
        {
            op.WriteLine($"  Could not write the test settings: {ex.Message}");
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
        op.WriteLine("  Entering parameter mode (C0400) for settings that can only be changed there ...");
        _ctl.Command(EnterPm, true);
        Thread.Sleep(2000);
        DriveControl.Try(() => _ctl.Command(EnterPm, false));
        _inPm = true;
        write();
    }

    private void LeavePm()
    {
        if (!_inPm) return;
        op.WriteLine("  Leaving parameter mode (C0200) ...");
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
        op.WriteLine($"  {drive.ReadText(Diag)}");
    }

    // ------------------------------------------------------------------ easy startup + enable

    private bool EnterEasyStartup()
    {
        op.Step("M0. Easy startup mode", "Activating easy startup mode (C4700) ...");
        var dcfg = drive.ReadBits(DriveCfg);
        bool ioReassigned = dcfg.HasValue && (dcfg.Value & 0x20) == 0;
        if (ioReassigned)
            _notes.Add("P-0-4088 bit 5 = 0: easy startup reassigns X31 inputs (input 1 = Drive ON)");
        _modulo = drive.ReadNumber(Modulo) is > 0 and var m ? m : 360;

        // Start from operating mode without an error (KSM seen in parameter mode with F2174 and a status word of 0).
        if (!_ctl.InOperatingMode())
        {
            op.WriteLine($"  The drive is not in operating mode ({drive.ReadText(Diag)}); switching to it (C0200) ...");
            var om = _ctl.EnsureOperatingMode();
            op.WriteLine($"  {om}");
            if (om.StartsWith("FAIL", StringComparison.Ordinal)) _notes.Add(om);
        }
        if (!HandleFault("before easy startup"))
        {
            _r["easy_startup"] = $"SKIPPED (drive fault: {_lastFault})";
            SkipAll($"drive fault before easy startup: {_lastFault}");
            return false;
        }
        if (!_ctl.InOperatingMode())             // the fault may have kept it out of operating mode
        {
            var om = _ctl.EnsureOperatingMode();
            if (om.Length > 0) op.WriteLine($"  {om}");
        }

        _easyActive = true;                      // from here on SafeStop clears C4700
        _ctl.Command(EasyCmd, true);
        bool active = WaitFor(() => Bit(drive.ReadBits(MasterStatus), 8), 10);
        if (!active)
        {
            _r["easy_startup"] = $"FAIL ({drive.ReadText(Diag)})";
            op.WriteLine($"  Easy startup mode did not become active: {drive.ReadText(Diag)}");
            return false;
        }
        _r["easy_startup"] = "OK";
        op.WriteLine($"  Easy startup mode active. {drive.ReadText(Diag)}");

        // Easy startup ignores S-0-0036 (P-0-0115 bit 3 cleared); motion comes from P-0-1206, selected by P-0-1200.
        _ctl.WriteWord(VelCtrlWord, 0);
        return true;
    }

    private bool Enable()
    {
        // S-0-0036 is not written: easy startup ignores it (motion comes from P-0-1206), and on drives whose master
        // communication maps it into the cyclic data (e.g. HCS02 demo units) it is write-protected.

        // A fault can be present already, e.g. F2074 / F2008 when the drive changes to operating mode.
        if (!HandleFault("before enable"))
        {
            SkipAll($"drive fault before enable: {_lastFault}");
            return false;
        }

        if (Ready() < 2)
        {
            op.WriteLine($"  Waiting for power: switch ON the {(isConverter ? "mains contactor" : "DC bus supply")} (release the E-Stop).");
            var waitPower = Stopwatch.StartNew();
            var key = op.Live(() =>
                    $"State {StateName()} ({(_ctl.InOperatingMode() ? "OM" : "not OM")})   DC bus {Live.F(drive.ReadNumber(cfg.Power.DcBusIdn))}   {Trunc(drive.ReadText(Diag), 40)}   [S = skip motion tests]",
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
        for (int attempt = 1; ; attempt++)
        {
            _ctl.WriteWord(CtrlEasy, _cwOn);
            op.WriteLine("  Enabling the drive (velocity command 0) ...");
            WaitFor(() => Ready() == 3 || HasFault(), M.EnableTimeoutS);
            if (Ready() == 3) break;

            // A fault while enabling: Drive ON off, record and clear it, then try once more.
            if (attempt == 1 && HasFault())
            {
                DriveControl.Try(() => _ctl.WriteWord(CtrlEasy, _cwOff));
                if (HandleFault("on enable")) continue;
            }
            var why = $"drive did not enable: {StateName()}, {drive.ReadText(Diag)}";
            op.WriteLine("  " + why);
            SkipAll(why);
            return false;
        }
        op.WriteLine($"  Drive enabled: {StateName()}, holding at standstill.");
        return true;
    }

    // ------------------------------------------------------------------ M1 jog

    private void Jog()
    {
        double rpm = Math.Abs(M.JogRpm);
        double expected = rpm * 6 * M.JogSeconds;           // rpm * 360 deg / 60 s * seconds
        double lo = expected * (1 - M.JogTolerance), hi = expected * (1 + M.JogTolerance);
        op.Step("M1. Jog",
            $"The axis turns FORWARD at {rpm:0.#} rpm for {M.JogSeconds:0.#} s, then BACK the same way.",
            $"Expected {expected:0} deg each way; PASS within ±{M.JogTolerance * 100:0}% ({lo:0}-{hi:0} deg). S = stop.");
        if (!EnsureAF("jog")) { _r["test_jog"] = $"SKIPPED ({NotAf()})"; return; }   // also when repeated after a fault
        int faultsBefore = _faults.Count;
        var fwd = Move(+rpm, "forward");
        bool canRev = !fwd.stopped && Go() && EnsureAF("jog back");
        var rev = canRev ? Move(-rpm, "back") : (moved: 0.0, maxRpm: 0.0, stopped: true);
        bool fault = _faults.Count > faultsBefore || _faultStop;

        _r["jog_expected_deg"] = Live.Csv(expected, "F0");
        _r["jog_fwd_deg"] = Live.Csv(fwd.moved, "F0");
        _r["jog_rev_deg"] = Live.Csv(rev.moved, "F0");
        _r["jog_max_rpm"] = Live.Csv(Math.Max(Math.Abs(fwd.maxRpm), Math.Abs(rev.maxRpm)));
        bool operatorStop = fwd.stopped || (canRev && rev.stopped);   // S or Ctrl+C
        if (operatorStop && !fault) { _r["test_jog"] = "SKIPPED (stopped)"; return; }

        var fails = new List<string>();
        if (!(fwd.moved >= lo && fwd.moved <= hi)) fails.Add($"forward {fwd.moved:+0;-0} deg");
        if (!canRev) fails.Add("back not run");
        else if (!(-rev.moved >= lo && -rev.moved <= hi)) fails.Add($"back {rev.moved:+0;-0} deg");
        if (fault) fails.Add($"drive fault {_lastFault}");
        _r["test_jog"] = fails.Count == 0 ? "PASS"
            : $"FAIL ({string.Join("; ", fails)}; expected {expected:0} deg ±{M.JogTolerance * 100:0}%)";
        op.WriteLine($"  Moved {fwd.moved:+0;-0} deg forward, {rev.moved:+0;-0} deg back (expected {expected:0}) -> {_r["test_jog"]}");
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
            key = op.Live(() =>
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
        if (Ready() != 3)
        {
            _notes.Add($"drive left AF during jog {label}: {StateName()} {drive.ReadText(Diag)}");
            CheckFault($"during jog {label}");
        }
        return (moved, maxRpm, key == LiveKey.Skip || _cancel);
    }

    // ------------------------------------------------------------------ M3 homing (last motion step: axis left at 0)

    private void Homing()
    {
        bool negative = Bit(drive.ReadBits(HomeParam), 0);
        op.Step("M3. Drive-controlled homing (C0600)",
            $"The axis turns {(negative ? "NEGATIVE" : "POSITIVE")} at {drive.ReadNumber(HomeVel):0.#} rpm until it finds its reference,",
            "then positions to the reference point (0) and stops there. S = stop.");
        if (!EnsureAF("homing")) { _r["test_homing"] = $"SKIPPED ({NotAf()})"; return; }

        // An axis that is already referenced does not home again: clear the reference first (C1500).
        if (Bit(drive.ReadBits(PosStatus), 0))
        {
            op.WriteLine("  Axis is already referenced - clearing the reference (C1500) ...");
            _ctl.Command(CancelRef, true);
            bool cleared = WaitFor(() => !Bit(drive.ReadBits(PosStatus), 0), 5);
            _ctl.Command(CancelRef, false);
            if (!cleared)
            {
                _r["test_homing"] = $"FAIL (reference not cleared by C1500: {drive.ReadText(Diag)})";
                op.WriteLine($"  -> {_r["test_homing"]}");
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
            key = op.Live(() =>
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
            op.WriteLine($"  Homing not completed: {why} -> FAIL");
            CheckFault("during homing");
            return;
        }

        var pos = drive.ReadNumber(PosFb);
        _r["home_position_deg"] = Live.Csv(pos, "F2");
        double err = pos is null ? double.NaN : Math.Abs(Unwrap(pos.Value));   // distance from 0 (modulo-aware)
        _r["test_homing"] = err <= M.Homing.PositionToleranceDeg ? "PASS"
            : $"FAIL (ended at {pos:0.##} deg, not within {M.Homing.PositionToleranceDeg} deg of 0)";
        op.WriteLine($"  Homed. Position {drive.ReadText(PosFb)} -> {_r["test_homing"]}");
    }

    // ------------------------------------------------------------------ M2 holding brake check

    private void Brake()
    {
        if (!Bit(drive.ReadBits(BrakeCtrl), 2))
        {
            _r["test_brake"] = "SKIPPED (no holding brake configured, P-0-0525 bit 2 = 0)";
            op.WriteLine($"\n  M2. Holding brake check skipped: {_r["test_brake"]}");
            return;
        }
        op.Step("M2. Holding brake check (C2100)",
            "The drive releases the brake and turns the motor slightly, then applies the brake and",
            "checks it holds against motor torque. The axis may move a few degrees. S = stop.",
            $"Brake torque {drive.ReadText("P-0-0540")}, nominal load {drive.ReadText("P-0-0547")}, test torque {drive.ReadText("P-0-0545")}.");
        if (!EnsureAF("brake check")) { _r["test_brake"] = $"SKIPPED ({NotAf()})"; return; }

        string lastOkBefore = drive.ReadText(BrakeLastOk);
        // Evidence for comparing drives: how long the check ran and how far the shaft moved from where it started.
        double? startPos = drive.ReadNumber(PosFb);
        double maxMove = 0;
        void TrackMove()
        {
            if (startPos is null || drive.ReadNumber(PosFb) is not { } p) return;
            maxMove = Math.Max(maxMove, Math.Abs(Unwrap(p - startPos.Value)));
        }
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
            key = op.Live(() =>
                {
                    TrackMove();
                    return $"Brake check ...  {Trunc(drive.ReadText(Diag), 45)}   status {Bits(drive.ReadBits(BrakeStatus))}   moved {maxMove:0.#} deg   [S = stop]";
                },
                autoStop: () => _cancel || Done() || sw.Elapsed.TotalSeconds > M.BrakeTimeoutS, intervalMs: 100);
            sw.Stop();
            TrackMove();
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
        _r["brake_check_s"] = Live.Csv(sw.Elapsed.TotalSeconds, "F1");
        _r["brake_max_move_deg"] = startPos is null ? "" : Live.Csv(maxMove, "F1");
        if (key == LiveKey.Skip || _cancel) { _r["test_brake"] = "SKIPPED (stopped)"; return; }
        bool ok = Bit(status, 1);
        _r["test_brake"] = ok ? "PASS"
            : $"FAIL ({(sw.Elapsed.TotalSeconds > M.BrakeTimeoutS ? $"timeout {M.BrakeTimeoutS:0} s; " : "")}{diag})";
        op.WriteLine($"  Brake status {Bits(status)} (bit 1 = check OK, 2 = release OK, 3 = holding torque OK), {diag} -> {_r["test_brake"]}");
        op.WriteLine($"  Check ran {sw.Elapsed.TotalSeconds:0.0} s; shaft moved up to {maxMove:0.#} deg from its start position.");
        CheckFault("during brake check");
    }

    // ------------------------------------------------------------------ M4 E-Stop

    private void EStop()
    {
        op.Step("M4. E-Stop",
            "The drive is enabled and holding the axis at standstill.",
            "Press the E-STOP now. The tool records automatically when the drive drops out of operation (AF).",
            "If you pressed it and nothing happens, press Enter. S = skip.");
        if (!EnsureAF("E-Stop")) { _r["test_estop"] = $"SKIPPED ({NotAf()})"; return; }

        string before = StateName();
        _r["estop_state_before"] = before;
        var key = op.Live(() =>
                $"{StateName()}   DC bus {Live.F(drive.ReadNumber(cfg.Power.DcBusIdn))}   E-Stop input {drive.ReadText(M.EStopInputIdn)}   [waiting for E-Stop; S = skip]",
            autoStop: () => _cancel || Ready() != 3);
        if (key == LiveKey.Skip || _cancel) { _r["test_estop"] = "SKIPPED"; return; }

        int readyAfter = Ready();
        _estopDropped = readyAfter != 3;         // the error it leaves (e.g. F2026) is expected, not a test fault
        // Switch Drive ON off at once so the drive cannot restart when the power comes back.
        DriveControl.Try(() => _ctl.WriteWord(CtrlEasy, _cwOff));
        Thread.Sleep(500);
        string after = StateName();
        _r["estop_state_after"] = after;
        _r["estop_diag_after"] = drive.ReadText(Diag);
        if (_estopDropped) _expectedCodes.Add(FaultCode(_r["estop_diag_after"]!));
        _r["estop_input_after"] = drive.ReadText(M.EStopInputIdn);
        _r["estop_dc_bus_V"] = Live.Csv(drive.ReadNumber(cfg.Power.DcBusIdn));
        _r["test_estop"] = readyAfter != 3 ? $"PASS ({before} -> {after})" : "FAIL (drive stayed in operation)";
        op.WriteLine($"  {before} -> {after}, {_r["estop_diag_after"]} -> {_r["test_estop"]}");
        op.WriteLine("  Release the E-Stop.");
    }

    // ------------------------------------------------------------------ stop / cleanup

    private void SafeStop()
    {
        if (!_easyActive) return;
        op.WriteLine("\n  Stopping: velocity 0, drive off, ending easy startup mode ...");
        var errs = new List<string?>
        {
            DriveControl.Try(() => _ctl.WriteWord(VelCtrlWord, 0)),
            _homeCmd ? DriveControl.Try(() => _ctl.Command(HomeCmd, false)) : null,
            _brakeCmd ? DriveControl.Try(() => _ctl.Command(BrakeCmd, false)) : null,
            _enabled ? DriveControl.Try(() => _ctl.WriteWord(CtrlEasy, _cwOff)) : null,
        };
        if (_enabled) WaitFor(() => Ready() != 3, 3);

        // A drive error after the E-Stop (e.g. undervoltage) is cleared with C0500 once the operator has released it.
        if (HasFault())
        {
            var fault = drive.ReadText(Diag);
            op.WriteLine($"  The drive shows an error: {fault}");
            // The error the E-Stop leaves (e.g. F2026) is expected; any other one is a fault met during the tests.
            if (!_estopDropped && !_faultCodes.Contains(FaultCode(fault))) RecordFault("at end", fault, "");
            else _expectedCodes.Add(FaultCode(fault));
            if (unattended) _notes.Add($"drive error cleared (C0500): {fault}");
            if (unattended || op.Confirm("  Release the E-Stop, then clear the drive error now (C0500 reset)? [Y/n]: ", defaultYes: true))
            {
                errs.Add(ClearFault());
                op.WriteLine($"  Diagnosis now: {drive.ReadText(Diag)}");
            }
        }

        errs.Add(DriveControl.Try(() => _ctl.Command(EasyCmd, false)));
        bool ended = WaitFor(() => !Bit(drive.ReadBits(MasterStatus), 8), 10);
        _easyActive = !ended;
        foreach (var e in errs.Where(e => e is not null)) _notes.Add("stop: " + e);
        if (!ended) _notes.Add("easy startup mode still active - check the drive");
        op.WriteLine(ended
            ? $"  Easy startup mode ended. {drive.ReadText(Diag)}"
            : "  WARNING: easy startup mode did not end - check the drive (panel or IndraWorks).");
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>Put the drive back in AF before a step; a fault left by the previous step is recorded and cleared first.</summary>
    private bool EnsureAF(string step)
    {
        if (Ready() == 3) return true;
        DriveControl.Try(() => _ctl.WriteWord(VelCtrlWord, 0));
        DriveControl.Try(() => _ctl.WriteWord(CtrlEasy, _cwOff));
        if (!HandleFault($"before {step}")) return false;
        Thread.Sleep(200);
        DriveControl.Try(() => _ctl.WriteWord(CtrlEasy, _cwOn));
        return WaitFor(() => Ready() == 3, M.EnableTimeoutS);
    }

    private string NotAf() => _faultStop ? $"drive fault: {_lastFault}" : $"drive not in AF: {StateName()}, {drive.ReadText(Diag)}";

    // ------------------------------------------------------------------ drive faults

    /// <summary>The drive has an error (class 1 diagnosis), see DriveControl.HasFault.</summary>
    private bool HasFault() => _ctl.HasFault();   // status word bit 13 or an F-code diagnosis

    /// <summary>After a step: if the drive dropped out with an error, switch Drive ON off and handle the fault.</summary>
    private void CheckFault(string where)
    {
        if (!HasFault()) return;
        _stepFaults++;
        DriveControl.Try(() => _ctl.WriteWord(CtrlEasy, _cwOff));
        HandleFault(where);
    }

    /// <summary>
    /// If the drive has an error: record it, then clear it with C0500 so the tests can go on (asks first in an
    /// interactive run). Not cleared, and the remaining motion tests are skipped, if the same fault comes back,
    /// MaxFaultClears is used up, or the operator says no. Returns true if there is no fault (any more).
    /// </summary>
    private bool HandleFault(string where)
    {
        if (!HasFault()) return true;
        var fault = drive.ReadText(Diag);
        op.WriteLine($"  DRIVE FAULT {where}: {fault}");
        if (fault.Contains(" RL ", StringComparison.Ordinal))
            op.WriteLine("  (RL: clearing it makes the drive take over the connected motor's parameters, stored in the drive.)");
        string? refuse = _faultCodes.Contains(FaultCode(fault)) ? "came back after clearing"
            : _faultClears >= M.MaxFaultClears ? $"limit of {M.MaxFaultClears} clear(s) reached"
            : null;
        if (refuse is null && !unattended
            && !op.Confirm("  Clear the fault (C0500 reset) and continue the motion tests? [Y/n]: ", defaultYes: true))
            refuse = "operator chose not to clear it";
        if (refuse is null)
        {
            _faultClears++;
            var err = ClearFault();
            if (WaitFor(() => !HasFault(), 5))
            {
                RecordFault(where, fault, "cleared, tests resumed");
                op.WriteLine($"  Fault cleared. {drive.ReadText(Diag)}");
                return true;
            }
            refuse = $"C0500 did not clear it{(err is null ? "" : ": " + err)}";
        }
        RecordFault(where, fault, "not cleared: " + refuse);
        _faultStop = true;
        op.WriteLine($"  Fault not cleared ({refuse}); the remaining motion tests are skipped.");
        return false;
    }

    private void RecordFault(string where, string fault, string outcome)
    {
        _faults.Add($"{where}: {fault}{(outcome.Length > 0 ? $" ({outcome})" : "")}");
        _faultCodes.Add(FaultCode(fault));
        _lastFault = fault;
    }

    /// <summary>C0500 Reset class 1 diagnostics. Returns null, or the error text. On "RL" faults (e.g. F2008) this also
    /// makes the drive take over the connected motor's parameters.</summary>
    private string? ClearFault()
    {
        var err = DriveControl.Try(() => _ctl.Command(ResetCmd, true));
        Thread.Sleep(1000);
        return DriveControl.Try(() => _ctl.Command(ResetCmd, false)) ?? err;
    }

    /// <summary>Error codes of faults that are expected (the E-Stop's), so the drive's error memory does not list them.</summary>
    private readonly HashSet<string> _expectedCodes = [];

    /// <summary>
    /// Diagnosis code from the display text ("F2074 Actual pos. ..." -> "F2074") or from an error memory entry
    /// (P-0-0192 "0xC00F2025" -> "F2025": the last 5 hex digits are the code, the digits before them are flags).
    /// "" for an empty entry (0).
    /// </summary>
    public static string FaultCode(string s)
    {
        var t = s.Trim().Split(' ', 2)[0].ToUpperInvariant();
        if (!t.StartsWith("0X")) return t.Trim('0').Length == 0 ? "" : t;
        t = t[2..].TrimStart('0');
        return t.Length <= 5 ? t : t[^5..];
    }

    /// <summary>The drive's error memory: P-0-0192 entries with their P-0-0193 time (control section seconds, null if
    /// unreadable). Null if P-0-0192 cannot be read.</summary>
    private List<(string Entry, double? Time)>? ReadErrorMemory()
    {
        var p = drive.Read(ErrorMemory);
        if (p.Error is not null || p.Value is null) return null;
        var entries = p.Value.Split([' ', ',', ';', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries);
        var times = _ctl.ReadList(ErrorMemoryTime);
        bool timed = times.Count == entries.Length;
        return entries.Select((e, i) => (e, timed ? times[i] : (double?)null)).ToList();
    }

    /// <summary>
    /// Faults the drive logged during the tests that the tool did not see itself (e.g. one that came and went
    /// between two reads): the new entries in the error memory, without the ones already recorded or expected.
    /// New = later than the newest entry before the tests (P-0-0193); if the times are missing, by comparing the lists.
    /// </summary>
    private void AddLoggedFaults(List<(string Entry, double? Time)>? before, List<(string Entry, double? Time)>? after)
    {
        if (before is null || after is null)
        {
            _notes.Add($"error memory {ErrorMemory} not readable; faults logged by the drive are not listed");
            return;
        }
        List<string>? added;
        if (before.Count > 0 && before.Concat(after).All(x => x.Time is not null))
        {
            double newest = before.Max(x => x.Time!.Value);
            added = after.Where(x => x.Time > newest).Select(x => x.Entry).ToList();
        }
        else added = NewErrorEntries(before.Select(x => x.Entry).ToList(), after.Select(x => x.Entry).ToList());
        if (added is null)
        {
            _notes.Add($"error memory {ErrorMemory} changed: {string.Join(" ", after.Take(5).Select(x => FaultCode(x.Entry)))}");
            return;
        }
        foreach (var e in added)
        {
            var code = FaultCode(e);
            if (code.Length == 0 || _faultCodes.Contains(code) || _expectedCodes.Contains(code)) continue;
            _faults.Add($"logged by drive: {code}");
            _faultCodes.Add(code);
        }
    }

    /// <summary>
    /// Entries added to an error memory list between two reads, whether the drive keeps the newest entry first or
    /// last and whether the list is a fixed-size ring (oldest dropped) or grows. Null if neither fits.
    /// </summary>
    public static List<string>? NewErrorEntries(IReadOnlyList<string> before, IReadOnlyList<string> after)
    {
        if (before.SequenceEqual(after)) return [];
        if (before.Count == 0) return after.ToList();
        // k < after.Count: at least one old entry must still be there, otherwise the change cannot be placed.
        for (int k = 1; k < after.Count; k++)            // newest first: after = new + before (oldest dropped)
            if (after.Skip(k).SequenceEqual(before.Take(after.Count - k))) return after.Take(k).ToList();
        for (int k = 1; k < after.Count; k++)            // newest last: after = before (oldest dropped) + new
        {
            int keep = after.Count - k;
            if (keep <= before.Count && after.Take(keep).SequenceEqual(before.Skip(before.Count - keep)))
                return after.Skip(keep).ToList();
        }
        return null;
    }

    private void SkipAll(string why)
    {
        foreach (var t in new[] { "test_jog", "test_homing", "test_brake", "test_estop" })
            _r.TryAdd(t, $"SKIPPED ({why})");
        _notes.Add(why);
    }

    /// <summary>Ready-for-operation bits 15/14 of P-0-0115: 0 not ready, 1 bb, 2 Ab, 3 AF; -1 unreadable.</summary>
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
}
