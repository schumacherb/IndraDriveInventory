using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace DriveInventory.Net;

/// <summary>A local IPv4 network adapter that drives can be searched on.</summary>
public sealed record Nic(
    int Index,
    string Name,
    string Description,
    OperationalStatus Status,
    IPAddress? Address,
    IPAddress? Mask,
    string Mac,
    bool HasDefaultGateway,
    long SpeedBps)
{
    public bool Usable => Status == OperationalStatus.Up && Address is not null && Mask is not null;
    public bool IsLinkLocal => Address is not null && Address.GetAddressBytes() is [169, 254, ..];

    /// <summary>True if this IPv4 address is on the adapter's subnet.</summary>
    public bool IsOnSubnet(string ip)
    {
        if (!IPAddress.TryParse(ip, out var a) || Address is null || Mask is null) return false;
        var x = a.GetAddressBytes(); var y = Address.GetAddressBytes(); var m = Mask.GetAddressBytes();
        for (int i = 0; i < 4; i++) if ((x[i] & m[i]) != (y[i] & m[i])) return false;
        return true;
    }
}

/// <summary>Adapter list and matching, with no operator interaction (the console prompt is in the CLI).</summary>
public static class NicSelector
{
    private static string StateFile => Path.Combine(AppContext.BaseDirectory, "last_nic.txt");

    /// <summary>All physical-ish adapters (Ethernet/Wi-Fi/USB), excluding loopback, tunnels and virtual adapters.</summary>
    public static List<Nic> List()
    {
        var result = new List<Nic>();
        int i = 1;
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces()
                     .Where(n => n.NetworkInterfaceType is NetworkInterfaceType.Ethernet
                                 or NetworkInterfaceType.GigabitEthernet
                                 or NetworkInterfaceType.FastEthernetT
                                 or NetworkInterfaceType.FastEthernetFx
                                 or NetworkInterfaceType.Wireless80211)
                     .Where(n => !n.Description.Contains("Virtual", StringComparison.OrdinalIgnoreCase)
                                 && !n.Description.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase)
                                 && !n.Description.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase)
                                 && !n.Description.Contains("Wi-Fi Direct", StringComparison.OrdinalIgnoreCase))
                     .OrderBy(n => n.Name))
        {
            var props = ni.GetIPProperties();
            var v4 = props.UnicastAddresses.FirstOrDefault(u => u.Address.AddressFamily == AddressFamily.InterNetwork);
            bool gw = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork
                                                      && !g.Address.Equals(IPAddress.Any));
            string mac = string.Join("-", ni.GetPhysicalAddress().GetAddressBytes().Select(b => b.ToString("X2")));
            result.Add(new Nic(i++, ni.Name, ni.Description, ni.OperationalStatus, v4?.Address, v4?.IPv4Mask, mac, gw,
                ni.OperationalStatus == OperationalStatus.Up ? ni.Speed : 0));
        }
        return result;
    }

    /// <summary>
    /// The adapter to offer when none is given: the last one chosen (if still usable), else the first without a
    /// default gateway (probably not the internet port), else the first usable one. Null if none is usable.
    /// </summary>
    public static Nic? DefaultChoice(IReadOnlyList<Nic> all)
    {
        var usable = all.Where(n => n.Usable).ToList();
        if (usable.Count == 0) return null;
        string? last = null;
        try { if (File.Exists(StateFile)) last = File.ReadAllText(StateFile).Trim(); } catch { /* ignore */ }
        return usable.FirstOrDefault(n => n.Name == last)
               ?? usable.FirstOrDefault(n => !n.HasDefaultGateway)
               ?? usable[0];
    }

    /// <summary>Remember an adapter chosen by the operator, to offer it as the default next time.</summary>
    public static void RememberChoice(Nic nic)
    {
        try { File.WriteAllText(StateFile, nic.Name); } catch { /* ignore */ }
    }

    /// <summary>Find an adapter by the # from List(), its IPv4 address, or its name / part of its name or description.</summary>
    public static Nic? Match(IReadOnlyList<Nic> all, string spec)
    {
        if (int.TryParse(spec, out var idx)) return all.FirstOrDefault(n => n.Index == idx);
        if (IPAddress.TryParse(spec, out var ip)) return all.FirstOrDefault(n => ip.Equals(n.Address));
        return all.FirstOrDefault(n => n.Name.Equals(spec, StringComparison.OrdinalIgnoreCase))
               ?? all.FirstOrDefault(n => n.Name.Contains(spec, StringComparison.OrdinalIgnoreCase)
                                          || n.Description.Contains(spec, StringComparison.OrdinalIgnoreCase));
    }
}
