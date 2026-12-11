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
}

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

    public static void Print(IEnumerable<Nic> nics)
    {
        Console.WriteLine($"{"#",-3} {"Name",-28} {"Status",-6} {"IPv4",-16} {"Mask",-16} {"MAC",-18} Notes");
        foreach (var n in nics)
        {
            var notes = new List<string>();
            if (n.HasDefaultGateway) notes.Add("has default gateway (likely your internet/LAN port)");
            if (n.IsLinkLocal) notes.Add("link-local 169.254 (no static IP set)");
            if (n.Status != OperationalStatus.Up) notes.Add("no link");
            Console.WriteLine($"{n.Index,-3} {Trunc(n.Name, 28),-28} {Short(n.Status),-6} {n.Address?.ToString() ?? "-",-16} " +
                              $"{n.Mask?.ToString() ?? "-",-16} {n.Mac,-18} {string.Join("; ", notes)}");
            Console.WriteLine($"    {n.Description}");
        }
    }

    /// <summary>
    /// Resolve --nic (index, IP, or name/description substring); otherwise prompt.
    /// The last interactive choice is remembered and offered as the default.
    /// </summary>
    public static Nic? Select(string? spec, bool interactive = true)
    {
        var all = List();
        if (!string.IsNullOrWhiteSpace(spec))
        {
            var match = Match(all, spec);
            if (match is null) { Console.Error.WriteLine($"No adapter matches --nic \"{spec}\"."); NicSelector.Print(all); return null; }
            if (!match.Usable) { Console.Error.WriteLine($"Adapter \"{match.Name}\" is not up or has no IPv4 address."); return null; }
            return match;
        }

        var usable = all.Where(n => n.Usable).ToList();
        if (usable.Count == 0)
        {
            Console.Error.WriteLine("No network adapter is up with an IPv4 address. Plug in the drive network adapter and try again.");
            Print(all);
            return null;
        }
        if (!interactive) return usable[0];

        string? last = null;
        try { if (File.Exists(StateFile)) last = File.ReadAllText(StateFile).Trim(); } catch { /* ignore */ }
        var def = usable.FirstOrDefault(n => n.Name == last)
                  ?? usable.FirstOrDefault(n => !n.HasDefaultGateway)
                  ?? usable[0];

        Console.WriteLine("Select the network adapter the drives are connected to:");
        Print(all);
        while (true)
        {
            Console.Write($"Adapter # [{def.Index} = {def.Name}]: ");
            var input = Console.ReadLine();
            if (input is null) return def;           // stdin closed: take default
            input = input.Trim();
            var chosen = input.Length == 0 ? def : Match(all, input);
            if (chosen is null) { Console.WriteLine("  Not recognised. Enter the # from the list."); continue; }
            if (!chosen.Usable) { Console.WriteLine("  That adapter is not up or has no IPv4 address."); continue; }
            if (chosen.HasDefaultGateway)
            {
                Console.Write("  This adapter has a default gateway and may be your internet/LAN port. Use it anyway? [y/N]: ");
                if (!(Console.ReadLine() ?? "").Trim().StartsWith("y", StringComparison.OrdinalIgnoreCase)) continue;
            }
            try { File.WriteAllText(StateFile, chosen.Name); } catch { /* ignore */ }
            return chosen;
        }
    }

    private static Nic? Match(List<Nic> all, string spec)
    {
        if (int.TryParse(spec, out var idx)) return all.FirstOrDefault(n => n.Index == idx);
        if (IPAddress.TryParse(spec, out var ip)) return all.FirstOrDefault(n => ip.Equals(n.Address));
        return all.FirstOrDefault(n => n.Name.Equals(spec, StringComparison.OrdinalIgnoreCase))
               ?? all.FirstOrDefault(n => n.Name.Contains(spec, StringComparison.OrdinalIgnoreCase)
                                          || n.Description.Contains(spec, StringComparison.OrdinalIgnoreCase));
    }

    private static string Short(OperationalStatus s) => s == OperationalStatus.Up ? "Up" : "Down";
    private static string Trunc(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "…";
}
