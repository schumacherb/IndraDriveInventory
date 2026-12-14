using DriveInventory.Net;

namespace DriveInventory.Drive;

/// <summary>Find drives on an adapter and move them to unique IPs, showing the steps to the operator.</summary>
public static class NetworkSetup
{
    /// <summary>S/IP browse on one adapter, with the result listed. Read-only.</summary>
    public static List<FoundDrive> Browse(Nic nic, int timeoutMs, IOperator op)
    {
        op.WriteLine($"\nBrowsing on {nic.Name} ({nic.Address}/{nic.Mask}) for {timeoutMs} ms ...");
        var drives = Discovery.Browse(nic, timeoutMs);
        if (drives.Count == 0)
        {
            op.WriteLine("No S/IP devices answered. Check cabling, link LEDs, and that the drive has finished booting.");
            return drives;
        }
        PrintDrives(nic, drives, op);
        return drives;
    }

    private static void PrintDrives(Nic nic, List<FoundDrive> drives, IOperator op)
    {
        op.WriteLine($"\nFound {drives.Count} device(s):");
        op.WriteLine($"{"#",-3} {"IP",-16} {"Subnet",-16} {"Gateway",-16} {"MAC",-18} {"Same subnet",-11} Name");
        for (int i = 0; i < drives.Count; i++)
        {
            var d = drives[i];
            string same = nic.IsOnSubnet(d.Ip) ? "yes" : "NO";
            op.WriteLine($"{i + 1,-3} {d.Ip,-16} {d.Subnet,-16} {d.Gateway,-16} {d.Mac,-18} {same,-11} {d.DisplayName}".TrimEnd());
        }
    }

    /// <summary>
    /// Show the IP plan, ask for confirmation (unless <paramref name="assumeYes"/>), apply, verify.
    /// Returns the result per drive ("changed", "unchanged" or an error text), or null if the operator declined.
    /// </summary>
    /// <param name="gateway">Gateway to set, or null for the adapter's default (see IpPlanner.DefaultGateway).</param>
    /// <param name="rulesPath">ip_rules.json to use, or null for the one next to the program.</param>
    public static Dictionary<FoundDrive, string>? PlanAndApplyIps(Nic nic, List<FoundDrive> drives, string? gateway,
        string? rulesPath, bool assumeYes, int timeoutMs, IOperator op)
    {
        var rules = IpRules.Load(rulesPath);
        op.WriteLine($"\nChecking which addresses are free (avoid .{string.Join(", .", rules.AvoidLastOctets)}; pool from .{rules.PoolStartLastOctet}) ...");
        var plans = IpPlanner.Plan(nic, drives, gateway, rules);
        op.WriteLine($"\nIP plan for adapter subnet {nic.Address}/{nic.Mask}:");
        op.WriteLine($"  {"MAC",-18} {"Now",-16} {"New IP",-16} {"Mask",-16} {"Gateway",-16} Reason");
        foreach (var p in plans)
            op.WriteLine($"  {p.Drive.Mac,-18} {p.Drive.Ip,-16} {(p.Action == IpAction.Change ? p.Ip : "(same)"),-16} {p.Mask,-16} {p.Gateway,-16} {p.Reason}");

        if (plans.All(p => p.Action == IpAction.NoChange))
        {
            op.WriteLine("  Nothing to change.");
            return plans.ToDictionary(p => p.Drive, _ => "unchanged");
        }
        if (!assumeYes &&
            !op.Confirm($"\nWrite these settings to {plans.Count(p => p.Action == IpAction.Change)} drive(s) (stored permanently)? [y/N]: ", defaultYes: false))
        {
            op.WriteLine("Cancelled; nothing written.");
            return null;
        }
        var result = IpSetter.ApplyAndVerify(nic, plans, timeoutMs, op);
        op.WriteLine("\nResult:");
        foreach (var p in plans) op.WriteLine($"  {p.Drive.Mac,-18} {result[p.Drive]}");
        return result;
    }
}
