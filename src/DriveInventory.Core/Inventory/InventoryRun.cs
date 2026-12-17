using DriveInventory.Drive;
using DriveInventory.Net;
using DriveInventory.Report;
using DriveInventory.Tests;

namespace DriveInventory.Inventory;

/// <summary>
/// The full inventory run: find the drives, move them to unique IPs, then per drive read the identity, record the
/// asset ID, run the hands-on and motion tests and append one CSV row. Everything shown to or asked from the
/// operator goes through <see cref="IOperator"/>.
/// </summary>
public sealed class InventoryRun(InventoryOptions options, IOperator op)
{
    // Loaded first, so a broken settings file stops the run before anything is asked or changed.
    private readonly List<IdentityField> _fields = DriveReader.LoadFields(options.FieldsPath);

    /// <summary>Run on the drives found on this adapter. Writes to the drives and moves the axes unless skipped in the options.</summary>
    public InventoryResult Run(Nic nic)
    {
        bool auto = options.Auto;
        string operatorName = options.OperatorName ?? (auto ? "auto" : op.Ask("Operator name: "));
        string runId = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        if (auto)
            op.WriteLine("UNATTENDED RUN (--auto): no operator steps. Mains/DC bus must be ON for every drive, axes free to turn.\n" +
                              "Per drive: identity, power reading, motion tests (jog, brake check, homing to 0). Switch, analog and E-Stop tests are skipped.");

        var before = NetworkSetup.Browse(nic, options.BrowseTimeoutMs, op);
        string? missingNote = null;
        while (options.ExpectedDrives is int expected && before.Count < expected)
        {
            op.WriteLine($"\nWARNING: {before.Count} of {expected} expected drive(s) answered; {expected - before.Count} missing.");
            op.WriteLine("  Check that they are powered and booted. In a daisy chain, one bad port or cable hides every drive");
            op.WriteLine("  behind it: look at the link LEDs after the last drive that was found.");
            if (auto)
            {
                missingNote = $"only {before.Count} of {expected} expected drives found";
                break;
            }
            if (!op.Ask($"  R = browse again, Enter = continue with {before.Count} drive(s): ").StartsWith("r", StringComparison.OrdinalIgnoreCase))
            {
                missingNote = $"only {before.Count} of {expected} expected drives found";
                break;
            }
            before = NetworkSetup.Browse(nic, options.BrowseTimeoutMs, op);
        }
        if (before.Count == 0) return NotRun(0);

        // 1-2: unique IPs on this subnet (an unattended run only changes IPs with --yes)
        Dictionary<FoundDrive, string>? ipResult = null;
        if (auto && !options.AssumeYes && !options.SkipIp)
            op.WriteLine("\nIP addresses are not changed in an unattended run (add --yes to allow it).");
        else if (!options.SkipIp)
        {
            ipResult = NetworkSetup.PlanAndApplyIps(nic, before, options.Gateway, options.IpRulesPath,
                options.AssumeYes, options.BrowseTimeoutMs, op);
            if (ipResult is null) return NotRun(before.Count);    // operator declined
        }
        var after = ipResult is null ? before : Discovery.Browse(nic, options.BrowseTimeoutMs);

        // Unattended: one safety confirmation for the whole batch, then no questions until the end.
        if (auto && !options.SkipMotion)
        {
            op.WriteLine($"\n  The motion tests will run on all {after.Count} drive(s) above, one after another, with NO further questions:");
            op.WriteLine("  jog forward/back, holding brake check, homing to 0. Before you start, make sure that for EVERY drive");
            op.WriteLine("  the mains contactor / DC bus is ON, the E-Stop is released, the axis is free to turn and nobody is near it.");
            if (!op.Confirm("  Start the unattended run now? The axes will move. [y/N]: ", defaultYes: false))
            {
                op.WriteLine("Cancelled; nothing tested.");
                return NotRun(before.Count);
            }
        }

        var testCfg = TestConfig.Load(options.TestsPath);
        var columns = Columns(_fields, testCfg);
        bool runTests = !options.SkipTests;
        bool runMotion = !options.SkipMotion;
        var csvPath = CsvLog.ResolvePath(options.Output);
        var knownTags = AssetTags.Load(Path.GetDirectoryName(Path.GetFullPath(csvPath))!);   // before a new file is started
        var csv = new CsvLog(csvPath, columns, op);

        int ok = 0;
        foreach (var d0 in before)
        {
            var d = after.FirstOrDefault(a => a.Mac == d0.Mac) ?? d0;
            op.WriteLine($"\n=== Drive {d.Mac}  ({d.Ip}) ===");
            var row = new Dictionary<string, string?>
            {
                ["timestamp"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                ["run_id"] = runId,
                ["run_mode"] = auto ? "auto" : "interactive",
                ["operator"] = operatorName,
                ["pc"] = Environment.MachineName,
                ["tool_version"] = options.ToolVersion,
                ["adapter"] = $"{nic.Name} {nic.Address}/{nic.Mask}",
                ["mac"] = d.Mac,
                ["node_id"] = d.NodeId,
                ["ip_before"] = d0.Ip, ["mask_before"] = d0.Subnet, ["gateway_before"] = d0.Gateway,
                ["ip"] = d.Ip, ["mask"] = d.Subnet, ["gateway"] = d.Gateway,
                ["ip_change"] = ipResult?.GetValueOrDefault(d0) ?? "skipped",
            };
            var notes = new List<string>();
            if (missingNote is not null) notes.Add(missingNote);

            // 3: communication check + 5: identity
            if (!nic.IsOnSubnet(d.Ip))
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
                    // Same language on every drive, so diagnosis texts in the results are comparable.
                    if (drive.IsConnected && testCfg.ApplyLanguage(drive) is { } lang)
                    {
                        notes.Add("language: " + lang);
                        op.WriteLine($"  Language set: {lang}");
                    }
                    foreach (var f in _fields)
                    {
                        var p = drive.Read(f.Idn);
                        row[f.Column] = DriveReader.CsvValue(f, p);
                        if (p.Error is not null) notes.Add($"{f.Idn}: {p.Error}");
                    }
                    PrintIdentity(row, notes);
                    // Asset ID: stored on the drive in S-0-1302.0.3 (Application type); earlier results as fallback.
                    var driveTag = DriveAssetId.Read(drive);
                    var csvTag = knownTags.Find(row.GetValueOrDefault("drive_serial"));
                    var (candidate, source) = driveTag is not null ? (driveTag, "drive")
                                            : csvTag is not null ? (csvTag, "earlier results") : ((string?)null, "");
                    if (auto)
                    {
                        // unattended: trust what is on record, never write
                        row["asset_tag"] = candidate ?? "";
                        row["asset_tag_source"] = candidate is null ? "none" : source;
                        op.WriteLine($"  {"asset_tag",-24} {(candidate is null ? "(none on drive or on record)" : $"{candidate}  (from {source})")}");
                    }
                    else
                    {
                        AskLabel(nic, d, row, candidate, source);
                        var tag = row.GetValueOrDefault("asset_tag") ?? "";
                        row["asset_tag_source"] = tag.Length == 0 ? "none" : tag == candidate ? source : "operator";
                        if (tag.Length > 0 && tag != driveTag) DriveAssetId.Store(drive, tag, notes, op);
                    }

                    // Phase 2: operator-guided tests on this drive (unattended: power reading only)
                    if (auto && runTests && row["comm_check"] == "OK")
                        foreach (var kv in new HandsOnTests(drive, testCfg, row.GetValueOrDefault("drive_type_code") ?? "", op).RunUnattended())
                            row[kv.Key] = kv.Value;
                    else if (runTests && row["comm_check"] == "OK")
                    {
                        var ans = op.Ask("\n  Run the hands-on tests (power, digital inputs, analog input) on this drive now? [Y/n]: ");
                        if (!ans.StartsWith("n", StringComparison.OrdinalIgnoreCase))
                            foreach (var kv in new HandsOnTests(drive, testCfg, row.GetValueOrDefault("drive_type_code") ?? "", op).RunAll())
                                row[kv.Key] = kv.Value;
                    }

                    // Phase 3: motion tests in easy startup mode (MotionTests shows the safety notes and asks first)
                    if (runMotion && row["comm_check"] == "OK")
                        foreach (var kv in new MotionTests(drive, testCfg, testCfg.IsConverter(row.GetValueOrDefault("drive_type_code") ?? ""), op, unattended: auto).RunAll())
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
                op.WriteLine($"  Comm check: {row.GetValueOrDefault("comm_check")}");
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

        op.WriteLine($"\n{ok}/{before.Count} drive(s) OK. Results appended to {csv.Path}");
        return new InventoryResult(true, ok, before.Count, csv.Path);
    }

    private static InventoryResult NotRun(int found) => new(false, 0, found, null);

    /// <summary>The CSV columns of a run, in order.</summary>
    public static List<string> Columns(IReadOnlyList<IdentityField> fields, TestConfig testCfg)
    {
        var columns = new List<string>
        {
            "timestamp", "run_id", "run_mode", "operator", "pc", "tool_version", "adapter",
            "asset_tag", "asset_tag_source", "mac", "node_id",
            "ip_before", "mask_before", "gateway_before",
            "ip", "mask", "gateway", "ip_change", "comm_check",
        };
        columns.AddRange(fields.Select(f => f.Column));
        columns.Add("brake_configured");
        columns.AddRange(testCfg.Columns());
        columns.AddRange(MotionTests.Columns());
        columns.Add("notes");
        return columns;
    }

    private void PrintIdentity(Dictionary<string, string?> row, List<string> notes)
    {
        op.WriteLine($"  Comm check: {row["comm_check"]}");
        foreach (var f in _fields.Where(f => !string.IsNullOrEmpty(row.GetValueOrDefault(f.Column))))
            op.WriteLine($"  {f.Column,-24} {row[f.Column]}");
        row["brake_configured"] = BrakeConfigured(row);
        if (row["brake_configured"] is { Length: > 0 } bc) op.WriteLine($"  {"brake_configured",-24} {bc}");
        if (row.GetValueOrDefault("motor_type_configured") is { Length: > 0 } cfg
            && row.GetValueOrDefault("motor_type_nameplate") is { Length: > 0 } np && cfg != np)
        {
            notes.Add("configured motor type differs from motor nameplate");
            op.WriteLine("  NOTE: configured motor type (S-0-0141) differs from the motor nameplate.");
        }
    }

    /// <summary>Flash the drive until Enter so the operator can find it, and record their label for it.</summary>
    private void AskLabel(Nic nic, FoundDrive d, Dictionary<string, string?> row, string? candidate, string source = "")
    {
        using (SipUdp.IdentifyUntilStopped(nic, d.NodeIdBytes, out bool ack))
        {
            op.WriteLine();
            op.WriteLine(ack
                ? $"  >> The drive with serial {row.GetValueOrDefault("drive_serial") ?? d.Mac} is now FLASHING its display."
                : "  >> Identify was not acknowledged; the drive may not flash.");
            op.WriteLine("     It keeps flashing until you press Enter.");
            if (candidate is null)
            {
                op.WriteLine("     If you mark your units (e.g. an inventory sticker, trainer number or \"Bench 3, left\"),");
                op.WriteLine($"     type that asset ID now. It is saved in the CSV and stored on the drive ({DriveAssetId.Idn}, max {DriveAssetId.MaxBytes} bytes).");
                row["asset_tag"] = op.Ask("     Asset ID for this unit (or just Enter to skip): ");
            }
            else
            {
                op.WriteLine($"     Asset ID from {source}: \"{candidate}\"");
                var a = op.Ask("     Enter accepts it, or type a different asset ID: ");
                row["asset_tag"] = a.Length == 0 ? candidate : a;
            }
        }
    }

    /// <summary>
    /// "yes"/"no" from P-0-0525 bit 2 "Holding brake available" (the drive's own brake setting, also used by the
    /// motion tests to skip the brake check); "" if unreadable. Note P-0-0540 brake torque can be non-zero without a brake.
    /// </summary>
    private static string BrakeConfigured(Dictionary<string, string?> row)
    {
        var bits = DriveReader.ParseBits(row.GetValueOrDefault("brake_control_word"));
        return bits is null ? "" : ((bits.Value >> 2) & 1) == 1 ? "yes" : "no";
    }
}
