using DriveInventory.Net;
using EAL.Utils;

namespace DriveInventory.Drive;

public static class IpSetter
{
    /// <summary>
    /// Sends S/IP SetIP to one node (addressed by node identifier + MAC, so it works across subnets) and
    /// stores the settings persistently in the drive. DHCP is set to disabled (static addressing).
    /// </summary>
    public static void Apply(Nic nic, IpPlan plan, int timeoutMs = 4000)
    {
        BrowseDevices.SetDeviceIp(
            plan.Drive.NodeIdBytes,
            plan.Drive.MacBytes,
            0,                              // DHCP disabled
            nic.Address!.ToString(),
            plan.Ip, plan.Mask, plan.Gateway,
            true,                           // store persistent
            plan.Drive.HostName,            // keep existing host name
            timeoutMs);
    }

    private static bool Matches(FoundDrive? now, IpPlan p) =>
        now is not null && now.Ip == p.Ip && now.Subnet == p.Mask && now.Gateway == p.Gateway;

    /// <summary>Apply all changes, then browse again and check each drive reports its new settings.</summary>
    public static Dictionary<FoundDrive, string> ApplyAndVerify(Nic nic, IReadOnlyList<IpPlan> plans, int browseTimeoutMs)
    {
        var result = new Dictionary<FoundDrive, string>();
        foreach (var p in plans.Where(p => p.Action == IpAction.Change))
        {
            Console.Write($"  {p.Drive.Mac}: {p.Drive.Ip} -> {p.Ip} / {p.Mask} / gw {p.Gateway} ... ");
            try { Apply(nic, p); Console.WriteLine("sent"); }
            catch (Exception ex) { Console.WriteLine($"FAILED: {ex.Message}"); result[p.Drive] = "failed: " + ex.Message; }
        }

        // Give the drives time to re-bind; browse up to 3 times until every drive reports its new settings.
        var pending = plans.Where(p => !result.ContainsKey(p.Drive)).ToList();
        List<FoundDrive> after = [];
        for (int attempt = 0; attempt < 3 && pending.Count > 0; attempt++)
        {
            Thread.Sleep(attempt == 0 ? 1000 : 2000);
            after = Discovery.Browse(nic, browseTimeoutMs);
            pending = pending.Where(p => !Matches(after.FirstOrDefault(a => a.Mac == p.Drive.Mac), p)).ToList();
        }

        foreach (var p in plans)
        {
            if (result.ContainsKey(p.Drive)) continue;
            var now = after.FirstOrDefault(a => a.Mac == p.Drive.Mac);
            if (Matches(now, p)) result[p.Drive] = p.Action == IpAction.Change ? "changed" : "unchanged";
            else if (now is null)
                result[p.Drive] = "not answering after change - the new address may not be active yet; reboot the drive";
            else result[p.Drive] = $"mismatch: drive reports {now.Ip}/{now.Subnet}/gw {now.Gateway}";
        }
        return result;
    }
}
