using System.Reflection;
using DriveInventory.Drive;
using DriveInventory.Net;
using DriveInventory.Report;
using DriveInventory.Tests;

namespace DriveInventory;

public static class Program
{
    private static readonly string Version =
        Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";

    /// <summary>Operator interaction for the Core classes (tests, CSV, SetIP): the console.</summary>
    private static readonly ConsoleOperator Op = new();

    private const string DefaultCsvName = "inventory_results.csv";

    private static string DefaultCsv => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "DriveInventory", "results", DefaultCsvName);

    /// <summary>
    /// The CSV to append to. --out may be a file ("D:\runs\week1.csv") or a folder ("D:\runs", "D:\runs\"):
    /// an existing folder, a trailing \ or a name without an extension means a folder, and the default file name
    /// is used inside it. Environment variables (%USERPROFILE%) are expanded; relative paths are from the current folder.
    /// </summary>
    private static string ResolveCsvPath(string? arg)
    {
        if (string.IsNullOrWhiteSpace(arg)) return DefaultCsv;
        var p = Environment.ExpandEnvironmentVariables(arg.Trim().Trim('"'));
        bool isFolder = p.EndsWith('\\') || p.EndsWith('/') || Directory.Exists(p) || !Path.HasExtension(p);
        return Path.GetFullPath(isFolder ? Path.Combine(p, DefaultCsvName) : p);
    }

    private static readonly string Usage = $"""
        DriveInventory {Version} - IndraDrive discovery, identification, hands-on and motion tests (Phase 3)

        Main command:
          inventory [--nic N] [--operator NAME] [--gateway G] [--out file.csv|folder] [--yes] [--no-ip] [--no-tests] [--no-motion]
              Find drives, move them to unique IPs on the adapter's subnet (asks first),
              read identity data, flash each one, run the guided tests (power, digital inputs,
              analog input), then the motion tests (asks first), append one CSV row per drive.
              --auto  Unattended (needs --nic): no prompts. Identity, power reading and motion tests
                      (jog, brake check, homing to 0) on every drive; switch/analog/E-Stop skipped;
                      asset tag taken from earlier results by drive serial; IPs changed only with --yes.

        Tests on one drive (results printed, not saved):
          test   --ip A                           Run the guided tests (read-only)
          motion --ip A [--auto]                  Run the motion tests: easy startup mode, jog, brake check,
                                                  homing, E-Stop (not with --auto). WRITES TO THE DRIVE, THE AXIS MOVES.
          watch  --ip A                           Live view of inputs, analog, voltages, state, diagnosis

        Building blocks:
          nics                                    List network adapters
          discover [--nic N] [--timeout ms]       S/IP browse on one adapter (read-only)
          identify [--nic N] [--mac XX:XX:..]     Flash a drive's LED (all found drives if no --mac)
          setip    [--nic N] [--gateway G] [--yes]   Plan and apply unique IPs (asks first)
          setip    --mac M --ip A [--mask S] [--gateway G]   Set one drive to an exact address (asks first)
          info     --ip A                         Read identity fields (read-only)
          params   --ip A [--grep REGEX] [--values]  List the drive's parameters by name (read-only)

        --nic accepts the # from 'nics', the adapter's IPv4 address, or part of its name.
        Without --nic you are asked to choose; the choice is remembered as the next default.
        Default CSV: {DefaultCsv}
        --out takes a CSV file or a folder (then {DefaultCsvName} inside it). Earlier asset IDs are looked up
        in every CSV in that same folder.
        """;

    public static int Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help") { Console.WriteLine(Usage); return 0; }
        var opts = ParseOptions(args.Skip(1).ToArray());
        try
        {
            return args[0].ToLowerInvariant() switch
            {
                "nics" => Nics(),
                "discover" => Discover(opts, out _, out _),
                "identify" => Identify(opts),
                "setip" => SetIp(opts),
                "info" => Info(opts),
                "params" => Params(opts),
                "inventory" => Inventory(opts),
                "selftest" => SelfTest(),
                "test" => Test(opts),
                "motion" => Motion(opts),
                "watch" => Watch(opts),
                _ => Fail($"Unknown command '{args[0]}'.\n\n{Usage}", 2),
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"ERROR: {ex.GetType().Name}: {ex.Message}");
            if (ex.InnerException is not null) Console.Error.WriteLine($"  inner: {ex.InnerException.Message}");
            return 1;
        }
    }

    // ---------------------------------------------------------------- building blocks

    private static int Nics()
    {
        NicPrompt.Print(NicSelector.List());
        return 0;
    }

    private static int Discover(Dictionary<string, string> o, out List<FoundDrive> drives, out Nic? nic)
    {
        drives = [];
        nic = NicPrompt.Select(o.GetValueOrDefault("nic"));
        if (nic is null) return 1;
        drives = Browse(nic, o);
        return drives.Count == 0 ? 1 : 0;
    }

    private static List<FoundDrive> Browse(Nic nic, Dictionary<string, string> o)
    {
        int timeout = Timeout(o);
        Console.WriteLine($"\nBrowsing on {nic.Name} ({nic.Address}/{nic.Mask}) for {timeout} ms ...");
        var drives = Discovery.Browse(nic, timeout);
        if (drives.Count == 0)
        {
            Console.WriteLine("No S/IP devices answered. Check cabling, link LEDs, and that the drive has finished booting.");
            return drives;
        }
        PrintDrives(nic, drives);
        return drives;
    }

    private static void PrintDrives(Nic nic, List<FoundDrive> drives)
    {
        Console.WriteLine($"\nFound {drives.Count} device(s):");
        Console.WriteLine($"{"#",-3} {"IP",-16} {"Subnet",-16} {"Gateway",-16} {"MAC",-18} {"Same subnet",-11} Name");
        for (int i = 0; i < drives.Count; i++)
        {
            var d = drives[i];
            string same = SameSubnet(nic, d.Ip) ? "yes" : "NO";
            Console.WriteLine($"{i + 1,-3} {d.Ip,-16} {d.Subnet,-16} {d.Gateway,-16} {d.Mac,-18} {same,-11} {d.DisplayName}".TrimEnd());
        }
    }

    private static int Identify(Dictionary<string, string> o)
    {
        int rc = Discover(o, out var drives, out var nic);
        if (rc != 0 || nic is null) return rc;
        var targets = o.TryGetValue("mac", out var mac)
            ? drives.Where(d => NormMac(d.Mac) == NormMac(mac)).ToList()
            : drives;
        if (targets.Count == 0) return Fail($"No found drive has MAC {mac}.", 1);
        foreach (var d in targets)
        {
            using (SipUdp.IdentifyUntilStopped(nic, d.NodeIdBytes, out bool ack))
            {
                Console.WriteLine($"  {d.Ip} ({d.Mac}): {(ack ? "flashing" : "identify not acknowledged")}");
                Ask("  Press Enter to stop flashing" + (targets.Count > 1 ? " and go to the next drive: " : ": "));
            }
        }
        return 0;
    }

    private static int SetIp(Dictionary<string, string> o)
    {
        int rc = Discover(o, out var drives, out var nic);
        if (rc != 0 || nic is null) return rc;

        // Manual override: one drive (by MAC) to an exact address, e.g. for recovery tests.
        if (o.TryGetValue("mac", out var mac))
        {
            var d = drives.FirstOrDefault(x => NormMac(x.Mac) == NormMac(mac));
            if (d is null) return Fail($"No found drive has MAC {mac}.", 1);
            if (!o.TryGetValue("ip", out var ip)) return Fail("setip --mac also needs --ip", 2);
            var plan = new IpPlan(d, IpAction.Change, ip, o.GetValueOrDefault("mask") ?? nic.Mask!.ToString(),
                o.GetValueOrDefault("gateway") ?? IpPlanner.DefaultGateway(nic), "manual");
            if (drives.Any(x => x != d && x.Ip == ip))
                Console.WriteLine($"WARNING: another drive already uses {ip}. This will create a duplicate IP.");
            if (!o.ContainsKey("yes") &&
                !Ask($"Write {plan.Ip} / {plan.Mask} / gw {plan.Gateway} to {d.Mac} (stored permanently)? [y/N]: ")
                    .StartsWith("y", StringComparison.OrdinalIgnoreCase))
            { Console.WriteLine("Cancelled; nothing written."); return 1; }
            var r = IpSetter.ApplyAndVerify(nic, [plan], Timeout(o), Op);
            Console.WriteLine($"  {d.Mac}: {r[d]}");
            return r[d] is "changed" ? 0 : 1;
        }

        var results = PlanAndApplyIps(nic, drives, o);
        return results is null || results.Values.Any(v => v is not ("changed" or "unchanged")) ? 1 : 0;
    }

    private static int Info(Dictionary<string, string> o)
    {
        if (!o.TryGetValue("ip", out var ip)) return Fail("info needs --ip <drive address>", 2);
        var fields = DriveReader.LoadFields(o.GetValueOrDefault("fields"));
        Console.WriteLine($"Connecting to {ip} ...");
        using var drive = new DriveReader(ip);
        Console.WriteLine(drive.IsConnected ? "Connected.\n" : "Connect returned but IsConnected is false.\n");
        Console.WriteLine($"  {"Column",-24} {"IDN",-16} {"Name (from drive)",-36} Value");
        foreach (var f in fields)
        {
            var p = drive.Read(f.Idn);
            var val = p.Error is null ? DriveReader.WithHours(p) : $"(error: {p.Error})";
            Console.WriteLine($"  {f.Column,-24} {f.Idn,-16} {Trunc(p.Name ?? "", 36),-36} {val}");
        }
        return 0;
    }

    /// <summary>List every IDN the drive has (S-0-0017) with its name; optional regex filter on IDN or name.</summary>
    private static int Params(Dictionary<string, string> o)
    {
        if (!o.TryGetValue("ip", out var ip)) return Fail("params needs --ip <drive address>", 2);
        var filter = o.TryGetValue("grep", out var g)
            ? new System.Text.RegularExpressions.Regex(g, System.Text.RegularExpressions.RegexOptions.IgnoreCase)
            : null;
        bool values = o.ContainsKey("values");

        using var drive = new DriveReader(ip);
        var idns = drive.AllIdns();
        Console.Error.WriteLine($"{idns.Count} IDNs in S-0-0017; reading names ...");
        int hits = 0;
        foreach (var idn in idns)
        {
            var name = drive.NameOnly(idn);
            if (filter is not null && !filter.IsMatch(idn) && !filter.IsMatch(name)) continue;
            hits++;
            if (!values) { Console.WriteLine($"{idn,-16} {name}"); continue; }
            var p = drive.Read(idn);
            Console.WriteLine($"{idn,-16} {Trunc(name, 44),-44} {(p.Error is null ? DriveReader.WithHours(p) : "(error: " + p.Error + ")")}");
        }
        Console.Error.WriteLine($"{hits} shown.");
        return 0;
    }

    // ---------------------------------------------------------------- inventory run

    private static int Inventory(Dictionary<string, string> o)
    {
        var fields = DriveReader.LoadFields(o.GetValueOrDefault("fields"));
        bool auto = o.ContainsKey("auto");
        if (auto && !o.ContainsKey("nic")) return Fail("--auto needs --nic (the drive adapter), so it never guesses the internet port.", 2);
        var nic = NicPrompt.Select(o.GetValueOrDefault("nic"));
        if (nic is null) return 1;

        string operatorName = o.GetValueOrDefault("operator") ?? (auto ? "auto" : Ask("Operator name: "));
        string runId = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        if (auto)
            Console.WriteLine("UNATTENDED RUN (--auto): no operator steps. Mains/DC bus must be ON for every drive, axes free to turn.\n" +
                              "Per drive: identity, power reading, motion tests (jog, brake check, homing to 0). Switch, analog and E-Stop tests are skipped.");

        var before = Browse(nic, o);
        if (before.Count == 0) return 1;

        // 1-2: unique IPs on this subnet (an unattended run only changes IPs with --yes)
        Dictionary<FoundDrive, string>? ipResult = null;
        if (auto && !o.ContainsKey("yes") && !o.ContainsKey("no-ip"))
            Console.WriteLine("\nIP addresses are not changed in an unattended run (add --yes to allow it).");
        else if (!o.ContainsKey("no-ip"))
        {
            ipResult = PlanAndApplyIps(nic, before, o);
            if (ipResult is null) return 1;    // operator declined
        }
        var after = ipResult is null ? before : Discovery.Browse(nic, Timeout(o));

        // Unattended: one safety confirmation for the whole batch, then no questions until the end.
        if (auto && !o.ContainsKey("no-motion"))
        {
            Console.WriteLine($"\n  The motion tests will run on all {after.Count} drive(s) above, one after another, with NO further questions:");
            Console.WriteLine("  jog forward/back, holding brake check, homing to 0. Before you start, make sure that for EVERY drive");
            Console.WriteLine("  the mains contactor / DC bus is ON, the E-Stop is released, the axis is free to turn and nobody is near it.");
            var go = Ask("  Start the unattended run now? The axes will move. [y/N]: ");
            if (!go.StartsWith("y", StringComparison.OrdinalIgnoreCase)) { Console.WriteLine("Cancelled; nothing tested."); return 1; }
        }

        var columns = new List<string>
        {
            "timestamp", "run_id", "run_mode", "operator", "pc", "tool_version", "adapter",
            "asset_tag", "asset_tag_source", "mac", "node_id",
            "ip_before", "mask_before", "gateway_before",
            "ip", "mask", "gateway", "ip_change", "comm_check",
        };
        columns.AddRange(fields.Select(f => f.Column));
        columns.Add("brake_configured");
        var testCfg = TestConfig.Load(o.GetValueOrDefault("tests"));
        columns.AddRange(testCfg.Columns());
        columns.AddRange(MotionTests.Columns());
        columns.Add("notes");
        bool runTests = !o.ContainsKey("no-tests");
        bool runMotion = !o.ContainsKey("no-motion");
        var csvPath = ResolveCsvPath(o.GetValueOrDefault("out"));
        var knownTags = AssetTags.Load(Path.GetDirectoryName(Path.GetFullPath(csvPath))!);   // before a new file is started
        var csv = new CsvLog(csvPath, columns, Op);

        int ok = 0;
        foreach (var d0 in before)
        {
            var d = after.FirstOrDefault(a => a.Mac == d0.Mac) ?? d0;
            Console.WriteLine($"\n=== Drive {d.Mac}  ({d.Ip}) ===");
            var row = new Dictionary<string, string?>
            {
                ["timestamp"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                ["run_id"] = runId,
                ["run_mode"] = auto ? "auto" : "interactive",
                ["operator"] = operatorName,
                ["pc"] = Environment.MachineName,
                ["tool_version"] = Version,
                ["adapter"] = $"{nic.Name} {nic.Address}/{nic.Mask}",
                ["mac"] = d.Mac,
                ["node_id"] = d.NodeId,
                ["ip_before"] = d0.Ip, ["mask_before"] = d0.Subnet, ["gateway_before"] = d0.Gateway,
                ["ip"] = d.Ip, ["mask"] = d.Subnet, ["gateway"] = d.Gateway,
                ["ip_change"] = ipResult?.GetValueOrDefault(d0) ?? "skipped",
            };
            var notes = new List<string>();

            // 3: communication check + 5: identity
            if (!SameSubnet(nic, d.Ip))
            {
                row["comm_check"] = "FAIL: not on adapter subnet";
                notes.Add("identity not read");
            }
            else
            {
                try
                {
                    using var drive = new DriveReader(d.Ip);
                    row["comm_check"] = drive.IsConnected ? "OK" : "FAIL: not connected";
                    foreach (var f in fields)
                    {
                        var p = drive.Read(f.Idn);
                        row[f.Column] = DriveReader.CsvValue(f, p);
                        if (p.Error is not null) notes.Add($"{f.Idn}: {p.Error}");
                    }
                    PrintIdentity(row, fields, notes);
                    // Asset ID: stored on the drive in S-0-1302.0.3 (Application type); earlier results as fallback.
                    var driveTag = ReadDriveTag(drive);
                    var csvTag = knownTags.Find(row.GetValueOrDefault("drive_serial"));
                    var (candidate, source) = driveTag is not null ? (driveTag, "drive")
                                            : csvTag is not null ? (csvTag, "earlier results") : ((string?)null, "");
                    if (auto)
                    {
                        // unattended: trust what is on record, never write
                        row["asset_tag"] = candidate ?? "";
                        row["asset_tag_source"] = candidate is null ? "none" : source;
                        Console.WriteLine($"  {"asset_tag",-24} {(candidate is null ? "(none on drive or on record)" : $"{candidate}  (from {source})")}");
                    }
                    else
                    {
                        AskLabel(nic, d, row, candidate, source);
                        var tag = row.GetValueOrDefault("asset_tag") ?? "";
                        row["asset_tag_source"] = tag.Length == 0 ? "none" : tag == candidate ? source : "operator";
                        if (tag.Length > 0 && tag != driveTag) StoreDriveTag(drive, tag, row, notes);
                    }

                    // Phase 2: operator-guided tests on this drive (unattended: power reading only)
                    if (auto && runTests && row["comm_check"] == "OK")
                        foreach (var kv in new HandsOnTests(drive, testCfg, row.GetValueOrDefault("drive_type_code") ?? "", Op).RunUnattended())
                            row[kv.Key] = kv.Value;
                    else if (runTests && row["comm_check"] == "OK")
                    {
                        var ans = Ask("\n  Run the hands-on tests (power, digital inputs, analog input) on this drive now? [Y/n]: ");
                        if (!ans.StartsWith("n", StringComparison.OrdinalIgnoreCase))
                            foreach (var kv in new HandsOnTests(drive, testCfg, row.GetValueOrDefault("drive_type_code") ?? "", Op).RunAll())
                                row[kv.Key] = kv.Value;
                    }

                    // Phase 3: motion tests in easy startup mode (MotionTests shows the safety notes and asks first)
                    if (runMotion && row["comm_check"] == "OK")
                        foreach (var kv in new MotionTests(drive, testCfg, testCfg.IsConverter(row.GetValueOrDefault("drive_type_code") ?? ""), Op, unattended: auto).RunAll())
                            row[kv.Key] = kv.Value;
                }
                catch (Exception ex)
                {
                    if (!row.ContainsKey("comm_check")) row["comm_check"] = "FAIL: " + ex.Message;
                    notes.Add("error: " + ex.Message);
                }
            }
            if (row.GetValueOrDefault("comm_check") is null or "" || !row["comm_check"]!.StartsWith("OK"))
            {
                Console.WriteLine($"  Comm check: {row.GetValueOrDefault("comm_check")}");
                if (!row.ContainsKey("asset_tag") && !auto)
                {
                    var t = knownTags.Find(row.GetValueOrDefault("drive_serial"));
                    AskLabel(nic, d, row, t, "earlier results");
                }
            }

            row["notes"] = string.Join("; ", notes);
            csv.Append(row);
            if (row["comm_check"] == "OK") ok++;
        }

        Console.WriteLine($"\n{ok}/{before.Count} drive(s) OK. Results appended to {csv.Path}");
        return ok == before.Count ? 0 : 1;
    }

    private static void PrintIdentity(Dictionary<string, string?> row, List<IdentityField> fields, List<string> notes)
    {
        Console.WriteLine($"  Comm check: {row["comm_check"]}");
        foreach (var f in fields.Where(f => !string.IsNullOrEmpty(row.GetValueOrDefault(f.Column))))
            Console.WriteLine($"  {f.Column,-24} {row[f.Column]}");
        row["brake_configured"] = BrakeConfigured(row);
        if (row["brake_configured"] is { Length: > 0 } bc) Console.WriteLine($"  {"brake_configured",-24} {bc}");
        if (row.GetValueOrDefault("motor_type_configured") is { Length: > 0 } cfg
            && row.GetValueOrDefault("motor_type_nameplate") is { Length: > 0 } np && cfg != np)
        {
            notes.Add("configured motor type differs from motor nameplate");
            Console.WriteLine("  NOTE: configured motor type (S-0-0141) differs from the motor nameplate.");
        }
    }

    /// <summary>Flash the drive until Enter so the operator can find it, and record their label for it.</summary>
    private static void AskLabel(Nic nic, FoundDrive d, Dictionary<string, string?> row, string? candidate, string source = "")
    {
        using (SipUdp.IdentifyUntilStopped(nic, d.NodeIdBytes, out bool ack))
        {
            Console.WriteLine();
            Console.WriteLine(ack
                ? $"  >> The drive with serial {row.GetValueOrDefault("drive_serial") ?? d.Mac} is now FLASHING its display."
                : "  >> Identify was not acknowledged; the drive may not flash.");
            Console.WriteLine("     It keeps flashing until you press Enter.");
            if (candidate is null)
            {
                Console.WriteLine("     If you mark your units (e.g. an inventory sticker, trainer number or \"Bench 3, left\"),");
                Console.WriteLine($"     type that asset ID now. It is saved in the CSV and stored on the drive ({DriveTagIdn}, max {DriveTagMaxBytes} bytes).");
                row["asset_tag"] = Ask("     Asset ID for this unit (or just Enter to skip): ");
            }
            else
            {
                Console.WriteLine($"     Asset ID from {source}: \"{candidate}\"");
                var a = Ask("     Enter accepts it, or type a different asset ID: ");
                row["asset_tag"] = a.Length == 0 ? candidate : a;
            }
        }
    }

    private const string DriveTagIdn = "S-0-1302.0.3";   // Application type: free text, stored, no effect on function
    private const int DriveTagMaxBytes = 40;

    /// <summary>Asset ID stored on the drive, or null if unset ("default"), empty or unreadable.</summary>
    private static string? ReadDriveTag(DriveReader drive)
    {
        var p = drive.Read(DriveTagIdn);
        var v = p.Error is null ? p.Value?.Trim() : null;
        return string.IsNullOrEmpty(v) || v.Equals("default", StringComparison.OrdinalIgnoreCase) ? null : v;
    }

    /// <summary>Write the asset ID to S-0-1302.0.3 (operator-entered or accepted ID that differs from the drive).</summary>
    private static void StoreDriveTag(DriveReader drive, string tag, Dictionary<string, string?> row, List<string> notes)
    {
        if (System.Text.Encoding.UTF8.GetByteCount(tag) > DriveTagMaxBytes)
        {
            notes.Add($"asset ID not stored on drive: longer than {DriveTagMaxBytes} bytes");
            Console.WriteLine($"     Not stored on the drive: longer than {DriveTagMaxBytes} bytes (CSV only).");
            return;
        }
        var err = new DriveControl(drive).WriteText(DriveTagIdn, tag);
        if (err is null) Console.WriteLine($"     Stored on the drive ({DriveTagIdn}).");
        else
        {
            notes.Add($"asset ID not stored on drive: {err}");
            Console.WriteLine($"     Could not store it on the drive: {err}");
        }
    }

    /// <summary>Run the hands-on tests against one drive and print the results (no CSV).</summary>
    private static int Test(Dictionary<string, string> o)
    {
        if (!o.TryGetValue("ip", out var ip)) return Fail("test needs --ip <drive address>", 2);
        var cfg = TestConfig.Load(o.GetValueOrDefault("tests"));
        using var drive = new DriveReader(ip);
        var type = drive.ReadText("S-0-1300.0.4");
        Console.WriteLine($"Drive {ip}: {type}");
        var r = new HandsOnTests(drive, cfg, type, Op).RunAll();
        Console.WriteLine("\nResults:");
        foreach (var c in cfg.Columns()) Console.WriteLine($"  {c,-22} {r.GetValueOrDefault(c)}");
        return 0;
    }

    /// <summary>Run the motion tests against one drive and print the results (no CSV). Writes to the drive; the axis moves.</summary>
    private static int Motion(Dictionary<string, string> o)
    {
        if (!o.TryGetValue("ip", out var ip)) return Fail("motion needs --ip <drive address>", 2);
        var cfg = TestConfig.Load(o.GetValueOrDefault("tests"));
        using var drive = new DriveReader(ip);
        var type = drive.ReadText("S-0-1300.0.4");
        Console.WriteLine($"Drive {ip}: {type}   {drive.ReadText("S-0-0095")}");
        var r = new MotionTests(drive, cfg, cfg.IsConverter(type), Op, unattended: o.ContainsKey("auto")).RunAll();
        Console.WriteLine("\nResults:");
        foreach (var c in MotionTests.Columns()) Console.WriteLine($"  {c,-20} {r.GetValueOrDefault(c)}");
        return 0;
    }

    /// <summary>Live view of the values the tests use - for checking wiring and the input bit mapping.</summary>
    private static int Watch(Dictionary<string, string> o)
    {
        if (!o.TryGetValue("ip", out var ip)) return Fail("watch needs --ip <drive address>", 2);
        var cfg = TestConfig.Load(o.GetValueOrDefault("tests"));
        using var drive = new DriveReader(ip);
        Console.WriteLine($"Watching {ip}. Bits of {cfg.DigitalInputs.Idn} shown with bit 0 on the RIGHT. Press Enter to stop.");
        Op.Live(() =>
        {
            var bits = drive.ReadBits(cfg.DigitalInputs.Idn);
            var b = bits is null ? "n/a" : Convert.ToString(bits.Value & 0xFFFF, 2).PadLeft(16, '0');
            return $"DI {b}  AI {Live.F3(drive.ReadNumber(cfg.AnalogInput.Idn))}  DC {Live.F(drive.ReadNumber(cfg.Power.DcBusIdn))}" +
                   $"  mains {Live.F(drive.ReadNumber(cfg.Power.MainsPeakIdn))}  E-Stop in {drive.ReadText(cfg.Motion.EStopInputIdn)}" +
                   $"  {State(drive.ReadBits("S-0-0135"))}  {Trunc(drive.ReadText("S-0-0095"), 30)}";
        });
        return 0;
    }

    /// <summary>Show the IP plan, ask for confirmation (unless --yes), apply, verify. null = declined.</summary>
    private static Dictionary<FoundDrive, string>? PlanAndApplyIps(Nic nic, List<FoundDrive> drives, Dictionary<string, string> o)
    {
        var rules = IpRules.Load(o.GetValueOrDefault("ip-rules"));
        Console.WriteLine($"\nChecking which addresses are free (avoid .{string.Join(", .", rules.AvoidLastOctets)}; pool from .{rules.PoolStartLastOctet}) ...");
        var plans = IpPlanner.Plan(nic, drives, o.GetValueOrDefault("gateway"), rules);
        Console.WriteLine($"\nIP plan for adapter subnet {nic.Address}/{nic.Mask}:");
        Console.WriteLine($"  {"MAC",-18} {"Now",-16} {"New IP",-16} {"Mask",-16} {"Gateway",-16} Reason");
        foreach (var p in plans)
            Console.WriteLine($"  {p.Drive.Mac,-18} {p.Drive.Ip,-16} {(p.Action == IpAction.Change ? p.Ip : "(same)"),-16} {p.Mask,-16} {p.Gateway,-16} {p.Reason}");

        if (plans.All(p => p.Action == IpAction.NoChange))
        {
            Console.WriteLine("  Nothing to change.");
            return plans.ToDictionary(p => p.Drive, _ => "unchanged");
        }
        if (!o.ContainsKey("yes"))
        {
            var ans = Ask($"\nWrite these settings to {plans.Count(p => p.Action == IpAction.Change)} drive(s) (stored permanently)? [y/N]: ");
            if (!ans.StartsWith("y", StringComparison.OrdinalIgnoreCase)) { Console.WriteLine("Cancelled; nothing written."); return null; }
        }
        var result = IpSetter.ApplyAndVerify(nic, plans, Timeout(o), Op);
        Console.WriteLine("\nResult:");
        foreach (var p in plans) Console.WriteLine($"  {p.Drive.Mac,-18} {result[p.Drive]}");
        return result;
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>
    /// "yes"/"no" from P-0-0525 bit 2 "Holding brake available" (the drive's own brake setting, also used by the
    /// motion tests to skip the brake check); "" if unreadable. Note P-0-0540 brake torque can be non-zero without a brake.
    /// </summary>
    private static string BrakeConfigured(Dictionary<string, string?> row)
    {
        var bits = DriveReader.ParseBits(row.GetValueOrDefault("brake_control_word"));
        return bits is null ? "" : ((bits.Value >> 2) & 1) == 1 ? "yes" : "no";
    }

    /// <summary>Drive state from S-0-0135 bits 15/14 (bb / Ab / AF), with +ERROR if bit 13 is set.</summary>
    private static string State(uint? sw) => sw is null ? "state n/a"
        : (((sw.Value >> 14) & 3) switch { 0 => "not ready", 1 => "bb", 2 => "Ab", _ => "AF" })
          + (((sw.Value >> 13) & 1) == 1 ? " +ERROR" : "");

    private static string NormMac(string m) => m.Replace(":", "").Replace("-", "").ToUpperInvariant();

    /// <summary>Offline checks of the IP planner (no network traffic: ping check disabled).</summary>
    private static int SelfTest()
    {
        Nic N(string ip, string mask) => new(0, "test", "test", System.Net.NetworkInformation.OperationalStatus.Up,
            System.Net.IPAddress.Parse(ip), System.Net.IPAddress.Parse(mask), "", false, 0);
        FoundDrive D(string ip, string mac) => new(ip, "255.255.255.0", "192.168.3.254", mac, mac, "", "", 0, [], []);
        var rules = IpRules.Default;   // avoid .1, pool from .101
        int fails = 0;
        void Check(string name, Nic nic, string gw, List<FoundDrive> drives, params string[] expected)
        {
            var got = IpPlanner.Plan(nic, drives, gw, rules, liveCheck: false).Select(p => p.Ip).ToArray();
            bool ok = got.SequenceEqual(expected);
            if (!ok) fails++;
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}: {string.Join(", ", got)}{(ok ? "" : "   expected " + string.Join(", ", expected))}");
        }
        var pc24 = N("192.168.3.250", "255.255.255.0");
        Check("two drives, same IP on PC subnet", pc24, "192.168.3.254", [D("192.168.3.13", "A"), D("192.168.3.13", "B")],
            "192.168.3.14", "192.168.3.15");
        Check("defaults 192.168.0.1 x3 (other subnet) -> pool", pc24, "192.168.3.254",
            [D("192.168.0.1", "A"), D("192.168.0.1", "B"), D("192.168.0.1", "C")], "192.168.3.101", "192.168.3.102", "192.168.3.103");
        Check("single default .1 on PC subnet -> pool", pc24, "192.168.3.254", [D("192.168.3.1", "A")], "192.168.3.101");
        Check("pool skips a kept .101", pc24, "192.168.3.254", [D("192.168.0.1", "A"), D("192.168.3.101", "B")],
            "192.168.3.102", "192.168.3.101");
        Check("duplicate next to a unique one", pc24, "192.168.3.254",
            [D("192.168.3.13", "A"), D("192.168.3.13", "B"), D("192.168.3.14", "C")], "192.168.3.15", "192.168.3.16", "192.168.3.14");
        Check("drive has the PC's address", pc24, "192.168.3.254", [D("192.168.3.250", "A")], "192.168.3.251");
        Check("drive has the gateway address", pc24, "192.168.3.254", [D("10.0.0.254", "A")], "192.168.3.2");
        Check("already correct", pc24, "192.168.3.254", [D("192.168.3.13", "A"), D("192.168.3.23", "B")], "192.168.3.13", "192.168.3.23");
        var pc16 = N("172.31.254.250", "255.255.0.0");
        Check("/16 PC: 192.168.x defaults -> 172.31.254.101+", pc16, "172.31.254.254",
            [D("192.168.0.1", "A"), D("192.168.0.1", "B")], "172.31.254.101", "172.31.254.102");
        Check("/16 PC: keep last octet in PC's /24 block", pc16, "172.31.254.254", [D("192.168.0.13", "A")], "172.31.254.13");
        Check("/16 PC: drive already on subnet keeps address", pc16, "172.31.254.254", [D("172.31.0.13", "A")], "172.31.0.13");
        Console.WriteLine($"default gateway for 172.31.254.250/16 without one set: {IpPlanner.DefaultGateway(pc16)}");

        void CheckOut(string? arg, string expected)
        {
            var got = ResolveCsvPath(arg);
            bool ok = string.Equals(got, expected, StringComparison.OrdinalIgnoreCase);
            if (!ok) fails++;
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  --out {arg ?? "(none)"}: {got}{(ok ? "" : "   expected " + expected)}");
        }
        CheckOut(null, DefaultCsv);
        CheckOut(@"D:\runs\week1.csv", @"D:\runs\week1.csv");
        CheckOut(@"D:\runs\", @"D:\runs\" + DefaultCsvName);
        CheckOut(@"D:\runs", @"D:\runs\" + DefaultCsvName);
        CheckOut(@"%TEMP%\x.csv", Path.GetFullPath(Path.Combine(Path.GetTempPath(), "x.csv")));

        // CSV file handling, in a temporary folder that is deleted afterwards.
        void CheckCsv(string name, Func<string, bool> run)
        {
            var dir = Path.Combine(Path.GetTempPath(), "DriveInventory_selftest_" + Guid.NewGuid().ToString("N"));
            bool ok;
            try { Directory.CreateDirectory(dir); ok = run(Path.Combine(dir, DefaultCsvName)); }
            catch (Exception ex) { ok = false; Console.WriteLine($"      {ex.GetType().Name}: {ex.Message}"); }
            finally { try { Directory.Delete(dir, true); } catch { /* ignore */ } }
            if (!ok) fails++;
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  csv: {name}");
        }
        string[] cols = ["a", "b", "c"];
        List<string> Others(string csv) => Directory.GetFiles(Path.GetDirectoryName(csv)!).Where(f => f != csv).ToList();
        CheckCsv("layout changed -> old file renamed, same file name continues", csv =>
        {
            File.WriteAllText(csv, "a,b\nold1,old2\n");
            var log = new CsvLog(csv, cols, Op);
            log.Append(new Dictionary<string, string?> { ["a"] = "1" });
            var others = Others(csv);
            return log.Path == csv && File.ReadAllLines(csv) is ["a,b,c", "1,,"]
                && others.Count == 1 && File.ReadAllLines(others[0]) is ["a,b", "old1,old2"];
        });
        CheckCsv("same layout -> rows appended, no new file", csv =>
        {
            new CsvLog(csv, cols, Op).Append(new Dictionary<string, string?> { ["a"] = "1" });
            var log = new CsvLog(csv, cols, Op);
            log.Append(new Dictionary<string, string?> { ["a"] = "2" });
            return log.Path == csv && File.ReadAllLines(csv) is ["a,b,c", "1,,", "2,,"] && Others(csv).Count == 0;
        });
        CheckCsv("layout changed, old file open (Excel) -> new time-stamped file", csv =>
        {
            File.WriteAllText(csv, "a,b\nold1,old2\n");
            CsvLog log;
            using (new FileStream(csv, FileMode.Open, FileAccess.Read, FileShare.Read)) log = new CsvLog(csv, cols, Op);
            log.Append(new Dictionary<string, string?> { ["a"] = "1" });
            return log.Path != csv && File.ReadAllLines(csv) is ["a,b", "old1,old2"]
                && File.ReadAllLines(log.Path) is ["a,b,c", "1,,"];
        });
        return fails == 0 ? 0 : 1;
    }

    private static int Timeout(Dictionary<string, string> o) =>
        int.TryParse(o.GetValueOrDefault("timeout"), out var t) ? t : 2000;

    private static string Ask(string prompt)
    {
        Console.Write(prompt);
        return (Console.ReadLine() ?? "").Trim();
    }

    private static bool SameSubnet(Nic nic, string ip)
    {
        if (!System.Net.IPAddress.TryParse(ip, out var a) || nic.Address is null || nic.Mask is null) return false;
        var x = a.GetAddressBytes(); var y = nic.Address.GetAddressBytes(); var m = nic.Mask.GetAddressBytes();
        for (int i = 0; i < 4; i++) if ((x[i] & m[i]) != (y[i] & m[i])) return false;
        return true;
    }

    private static Dictionary<string, string> ParseOptions(string[] a)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < a.Length; i++)
        {
            if (!a[i].StartsWith("--")) continue;
            var key = a[i][2..];
            d[key] = i + 1 < a.Length && !a[i + 1].StartsWith("--") ? a[++i] : "true";
        }
        return d;
    }

    private static int Fail(string msg, int code) { Console.Error.WriteLine(msg); return code; }
    private static string Trunc(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "…";
}
