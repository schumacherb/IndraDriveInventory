using System.Reflection;
using DriveInventory.Drive;
using DriveInventory.Inventory;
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

    private static readonly string Usage = $"""
        DriveInventory {Version} - IndraDrive discovery, identification, hands-on and motion tests (Phase 3)

        Main command:
          inventory [--nic N] [--operator NAME] [--gateway G] [--out file.csv|folder] [--yes] [--no-ip] [--no-tests] [--no-motion] [--expect N]
              Find drives, move them to unique IPs on the adapter's subnet (asks first),
              read identity data, flash each one, run the guided tests (power, digital inputs,
              analog input), then the motion tests (asks first), append one CSV row per drive.
              --expect N  Warn if fewer than N drives answer (interactive: R = browse again).
              --auto  Unattended (needs --nic): no prompts. Identity, power reading and motion tests
                      (jog, brake check, homing to 0) on every drive; switch/analog/E-Stop skipped;
                      asset tag taken from earlier results by drive serial; IPs changed only with --yes.

        Tests on one drive (results printed, not saved):
          test   --ip A                           Run the guided tests (sets the language; switches to operating
                                                  mode and clears a drive error before the power step)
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
        Default CSV: {CsvLog.DefaultPath}
        --out takes a CSV file or a folder (then {CsvLog.DefaultFileName} inside it). Earlier asset IDs are looked up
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
        drives = NetworkSetup.Browse(nic, Timeout(o), Op);
        return drives.Count == 0 ? 1 : 0;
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

        var results = NetworkSetup.PlanAndApplyIps(nic, drives, o.GetValueOrDefault("gateway"), o.GetValueOrDefault("ip-rules"),
            o.ContainsKey("yes"), Timeout(o), Op);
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
        bool auto = o.ContainsKey("auto");
        var run = new InventoryRun(new InventoryOptions
        {
            Auto = auto,
            OperatorName = o.GetValueOrDefault("operator"),
            AssumeYes = o.ContainsKey("yes"),
            SkipIp = o.ContainsKey("no-ip"),
            SkipTests = o.ContainsKey("no-tests"),
            SkipMotion = o.ContainsKey("no-motion"),
            Gateway = o.GetValueOrDefault("gateway"),
            BrowseTimeoutMs = Timeout(o),
            ExpectedDrives = int.TryParse(o.GetValueOrDefault("expect"), out var n) && n > 0 ? n : null,
            Output = o.GetValueOrDefault("out"),
            ToolVersion = Version,
            FieldsPath = o.GetValueOrDefault("fields"),
            TestsPath = o.GetValueOrDefault("tests"),
            IpRulesPath = o.GetValueOrDefault("ip-rules"),
        }, Op);
        if (auto && !o.ContainsKey("nic")) return Fail("--auto needs --nic (the drive adapter), so it never guesses the internet port.", 2);
        var nic = NicPrompt.Select(o.GetValueOrDefault("nic"));
        if (nic is null) return 1;
        return run.Run(nic).AllOk ? 0 : 1;
    }

    // ---------------------------------------------------------------- tests on one drive

    /// <summary>Run the hands-on tests against one drive and print the results (no CSV).</summary>
    private static int Test(Dictionary<string, string> o)
    {
        if (!o.TryGetValue("ip", out var ip)) return Fail("test needs --ip <drive address>", 2);
        var cfg = TestConfig.Load(o.GetValueOrDefault("tests"));
        using var drive = new DriveReader(ip);
        if (cfg.ApplyLanguage(drive) is { } lang) Console.WriteLine($"Language set: {lang}");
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
        if (cfg.ApplyLanguage(drive) is { } lang) Console.WriteLine($"Language set: {lang}");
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
                   $"  {State(drive.ReadBits("P-0-0115"))}  {Trunc(drive.ReadText("S-0-0095"), 30)}";
        });
        return 0;
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>Drive state from P-0-0115 bits 15/14 (bb / Ab / AF), with +ERROR if bit 13 is set. Same bits as
    /// S-0-0135, which stays 0 on drives with Sercos master communication (KSM) when there is no master.</summary>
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

        // Drive error memory: entries added between two reads, newest first or last, ring or growing list.
        void CheckErr(string name, string before, string after, string? expected)
        {
            static string[] L(string s) => s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var got = MotionTests.NewErrorEntries(L(before), L(after));
            string g = got is null ? "(null)" : string.Join(" ", got);
            bool ok = g == (expected ?? "(null)");
            if (!ok) fails++;
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  error memory {name}: {g}{(ok ? "" : "   expected " + (expected ?? "(null)"))}");
        }
        CheckErr("unchanged", "F2074 F2008 0 0", "F2074 F2008 0 0", "");
        CheckErr("newest first, ring", "F2074 F2008 0 0", "F2026 F2074 F2008 0", "F2026");
        CheckErr("newest first, ring, two new", "A B C D", "X Y A B", "X Y");
        CheckErr("newest last, ring", "A B C D", "B C D X", "X");
        CheckErr("newest last, growing", "A B", "A B X Y", "X Y");
        CheckErr("empty before", "0 0 0", "F2008 0 0", "F2008");
        CheckErr("all entries replaced (cannot place)", "A B C", "P Q R", null);
        CheckErr("real HCS01 format, newest first", "0xC00F2025 0x000F2074 0x000F2074", "0xC00F2026 0xC00F2025 0x000F2074", "0xC00F2026");
        foreach (var (s, want) in new[] { ("F2074 Actual pos. value", "F2074"), ("0xC00F2025", "F2025"), ("0x000F2074", "F2074"),
                     ("0xC30F4001", "F4001"), ("0x060F7013", "F7013"), ("0x00000000", ""), ("0", "") })
        {
            var got = MotionTests.FaultCode(s);
            if (got != want) fails++;
            Console.WriteLine($"{(got == want ? "PASS" : "FAIL")}  fault code \"{s}\": \"{got}\"");
        }

        foreach (var (s, want) in new[] { ("F2174 Loss of encoder 1 reference", true), ("A0012 Control and power sections ready", false),
                     ("E2050 Device overtemp. prewarning", false), ("C0200 Exit parameterization level", false), ("F", false), ("", false) })
        {
            bool got = DriveControl.IsFaultText(s);
            if (got != want) fails++;
            Console.WriteLine($"{(got == want ? "PASS" : "FAIL")}  is fault \"{s}\": {got}");
        }

        void CheckOut(string? arg, string expected)
        {
            var got = CsvLog.ResolvePath(arg);
            bool ok = string.Equals(got, expected, StringComparison.OrdinalIgnoreCase);
            if (!ok) fails++;
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  --out {arg ?? "(none)"}: {got}{(ok ? "" : "   expected " + expected)}");
        }
        CheckOut(null, CsvLog.DefaultPath);
        CheckOut(@"D:\runs\week1.csv", @"D:\runs\week1.csv");
        CheckOut(@"D:\runs\", @"D:\runs\" + CsvLog.DefaultFileName);
        CheckOut(@"D:\runs", @"D:\runs\" + CsvLog.DefaultFileName);
        CheckOut(@"%TEMP%\x.csv", Path.GetFullPath(Path.Combine(Path.GetTempPath(), "x.csv")));

        // CSV file handling, in a temporary folder that is deleted afterwards.
        void CheckCsv(string name, Func<string, bool> run)
        {
            var dir = Path.Combine(Path.GetTempPath(), "DriveInventory_selftest_" + Guid.NewGuid().ToString("N"));
            bool ok;
            try { Directory.CreateDirectory(dir); ok = run(Path.Combine(dir, CsvLog.DefaultFileName)); }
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
