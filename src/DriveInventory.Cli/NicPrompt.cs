using System.Net.NetworkInformation;

namespace DriveInventory.Net;

/// <summary>Console side of adapter selection: the adapter table and the "which adapter?" prompt.</summary>
public static class NicPrompt
{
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
        var all = NicSelector.List();
        if (!string.IsNullOrWhiteSpace(spec))
        {
            var match = NicSelector.Match(all, spec);
            if (match is null) { Console.Error.WriteLine($"No adapter matches --nic \"{spec}\"."); Print(all); return null; }
            if (!match.Usable) { Console.Error.WriteLine($"Adapter \"{match.Name}\" is not up or has no IPv4 address."); return null; }
            return match;
        }

        var def = NicSelector.DefaultChoice(all);
        if (def is null)
        {
            Console.Error.WriteLine("No network adapter is up with an IPv4 address. Plug in the drive network adapter and try again.");
            Print(all);
            return null;
        }
        if (!interactive) return all.First(n => n.Usable);

        Console.WriteLine("Select the network adapter the drives are connected to:");
        Print(all);
        while (true)
        {
            Console.Write($"Adapter # [{def.Index} = {def.Name}]: ");
            var input = Console.ReadLine();
            if (input is null) return def;           // stdin closed: take default
            input = input.Trim();
            var chosen = input.Length == 0 ? def : NicSelector.Match(all, input);
            if (chosen is null) { Console.WriteLine("  Not recognised. Enter the # from the list."); continue; }
            if (!chosen.Usable) { Console.WriteLine("  That adapter is not up or has no IPv4 address."); continue; }
            if (chosen.HasDefaultGateway)
            {
                Console.Write("  This adapter has a default gateway and may be your internet/LAN port. Use it anyway? [y/N]: ");
                if (!(Console.ReadLine() ?? "").Trim().StartsWith("y", StringComparison.OrdinalIgnoreCase)) continue;
            }
            NicSelector.RememberChoice(chosen);
            return chosen;
        }
    }

    private static string Short(OperationalStatus s) => s == OperationalStatus.Up ? "Up" : "Down";
    private static string Trunc(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "…";
}
