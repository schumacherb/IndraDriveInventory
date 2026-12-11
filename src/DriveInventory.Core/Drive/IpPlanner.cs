using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text.Json;
using DriveInventory.Net;

namespace DriveInventory.Drive;

public enum IpAction { NoChange, Change }

public sealed record IpPlan(FoundDrive Drive, IpAction Action, string Ip, string Mask, string Gateway, string Reason);

public sealed record IpRules(IReadOnlySet<int> AvoidLastOctets, int PoolStartLastOctet)
{
    public static IpRules Default => new(new HashSet<int> { 1 }, 101);

    public static IpRules Load(string? path = null)
    {
        path ??= Path.Combine(AppContext.BaseDirectory, "config", "ip_rules.json");
        if (!File.Exists(path)) return Default;
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var r = doc.RootElement;
        var avoid = r.TryGetProperty("avoidLastOctets", out var a)
            ? a.EnumerateArray().Select(e => e.GetInt32()).ToHashSet()
            : [1];
        int pool = r.TryGetProperty("poolStartLastOctet", out var p) ? p.GetInt32() : 101;
        return new IpRules(avoid, pool);
    }
}

/// <summary>
/// Plans unique addresses for discovered drives on the PC adapter's subnet (any subnet, any mask).
/// Rules, in order:
///  - Never assign: the PC's address, the gateway, network/broadcast addresses, an address two drives
///    share, an address another drive keeps or was given in this run, or an address something answers ARP on.
///  - A drive already on the subnet with a unique, allowed address keeps it (mask/gateway corrected if needed).
///  - Otherwise keep the drive's last octet on the PC's network, unless that octet is on the avoid list
///    (factory defaults such as .1): those start at the pool (.101) instead. If taken, count up to the next free one.
/// "Last octet" is taken within the PC's own /24 block, so 172.31.254.250/16 gives 172.31.254.x addresses.
/// </summary>
public static class IpPlanner
{
    public static List<IpPlan> Plan(Nic nic, IReadOnlyList<FoundDrive> drives, string? gatewayOverride,
        IpRules? rules = null, bool liveCheck = true)
    {
        rules ??= IpRules.Default;
        uint pc = ToU(nic.Address!), mask = ToU(nic.Mask!);
        uint net = pc & mask, bcast = net | ~mask;
        string maskStr = nic.Mask!.ToString();

        string gateway = gatewayOverride ?? DefaultGateway(nic);
        uint gw = IPAddress.TryParse(gateway, out var g) ? ToU(g) : 0;

        var taken = new HashSet<uint> { pc, net, bcast };
        if (gw != 0) taken.Add(gw);

        // An address held by two or more drives is given to none of them: one of them is usually in
        // F2190, and the PC's ARP cache may still map that address to the wrong drive for a while.
        var counts = drives.GroupBy(d => d.Ip).ToDictionary(x => x.Key, x => x.Count());
        foreach (var dup in counts.Where(c => c.Value > 1).Select(c => c.Key))
            if (IPAddress.TryParse(dup, out var da)) taken.Add(ToU(da));

        // Drives already on this subnet with a unique, allowed address keep it - reserve those first.
        var keep = new HashSet<FoundDrive>();
        foreach (var d in drives)
        {
            if (!IPAddress.TryParse(d.Ip, out var a)) continue;
            uint u = ToU(a);
            if ((u & mask) == net && !taken.Contains(u) && !rules.AvoidLastOctets.Contains((int)(u & 255)))
            {
                taken.Add(u);
                keep.Add(d);
            }
        }

        var plans = new List<IpPlan>();
        foreach (var d in drives)
        {
            if (keep.Contains(d))
            {
                bool settingsOk = d.Subnet == maskStr && d.Gateway == gateway;
                plans.Add(new IpPlan(d, settingsOk ? IpAction.NoChange : IpAction.Change, d.Ip, maskStr, gateway,
                    settingsOk ? "already correct" : "same IP; fix mask/gateway"));
                continue;
            }

            uint cur = IPAddress.TryParse(d.Ip, out var ca) ? ToU(ca) : 0;
            int octet = (int)(cur & 255);
            string reason;
            uint candidate;
            if (counts.GetValueOrDefault(d.Ip) > 1)
            {
                reason = rules.AvoidLastOctets.Contains(octet) ? "duplicate default IP; from pool" : "duplicate IP; next free";
                candidate = rules.AvoidLastOctets.Contains(octet) ? InSubnet(pc, mask, rules.PoolStartLastOctet) : InSubnet(pc, mask, octet);
            }
            else if (rules.AvoidLastOctets.Contains(octet))
            {
                reason = $"avoid .{octet}; from pool";
                candidate = InSubnet(pc, mask, rules.PoolStartLastOctet);
            }
            else
            {
                reason = "keep last octet";
                candidate = InSubnet(pc, mask, octet);
            }

            int tries = 0, limit = (int)Math.Min(~mask, 65534u);
            while (taken.Contains(candidate) || candidate <= net || candidate >= bcast
                   || rules.AvoidLastOctets.Contains((int)(candidate & 255))
                   || (liveCheck && candidate != cur && InUse(nic, candidate)))
            {
                if (reason == "keep last octet") reason = "last octet taken; next free";
                candidate = candidate + 1 >= bcast ? net + 1 : candidate + 1;
                if (++tries > limit) throw new InvalidOperationException("No free address left on this subnet.");
            }
            taken.Add(candidate);
            plans.Add(new IpPlan(d, IpAction.Change, FromU(candidate), maskStr, gateway, reason));
        }
        return plans;
    }

    /// <summary>Address with the given last octet in the PC's /24 block; falls back to the subnet's host range for masks narrower than /24.</summary>
    private static uint InSubnet(uint pc, uint mask, int lastOctet)
    {
        uint net = pc & mask;
        uint c = (pc & 0xFFFFFF00u) | (uint)(lastOctet & 255);
        return (c & mask) == net ? c : net | ((uint)lastOctet & ~mask);
    }

    /// <summary>The adapter's own gateway if it has one, otherwise .254 in the PC's /24 block (or the last host on small subnets).</summary>
    public static string DefaultGateway(Nic nic)
    {
        var ni = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => n.Name == nic.Name);
        var gw = ni?.GetIPProperties().GatewayAddresses
            .FirstOrDefault(x => x.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                                 && !x.Address.Equals(IPAddress.Any))?.Address;
        if (gw is not null) return gw.ToString();
        uint pc = ToU(nic.Address!), mask = ToU(nic.Mask!);
        uint net = pc & mask, bcast = net | ~mask;
        uint c = InSubnet(pc, mask, 254);
        return FromU(c > net && c < bcast && c != pc ? c : bcast - 1);
    }

    /// <summary>
    /// True if any device answers ARP for this address on the adapter's link (works even when ping is blocked).
    /// Falls back to ping if ARP cannot be sent. Cannot see drives whose Ethernet is shut down (F2190).
    /// </summary>
    private static bool InUse(Nic nic, uint candidate)
    {
        try
        {
            uint dest = ToNetworkOrder(candidate), src = ToNetworkOrder(ToU(nic.Address!));
            var mac = new byte[6];
            uint len = 6;
            int rc = SendARP(dest, src, mac, ref len);
            if (rc == 0) return true;            // someone answered
            if (rc is 67 or 31 or 1168) return false;  // ERROR_BAD_NET_NAME / GEN_FAILURE / NOT_FOUND = no answer
        }
        catch { /* fall back to ping */ }
        try { using var p = new Ping(); return p.Send(FromU(candidate), 300).Status == IPStatus.Success; }
        catch { return false; }
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern int SendARP(uint destIp, uint srcIp, byte[] macAddr, ref uint physAddrLen);

    private static uint ToNetworkOrder(uint hostOrder) =>
        BitConverter.ToUInt32(IPAddress.Parse(FromU(hostOrder)).GetAddressBytes(), 0);

    public static uint ToU(IPAddress a) { var b = a.GetAddressBytes(); return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]); }
    public static string FromU(uint u) => $"{u >> 24}.{(u >> 16) & 255}.{(u >> 8) & 255}.{u & 255}";
}
