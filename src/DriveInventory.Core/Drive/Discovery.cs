using DriveInventory.Net;
using EAL.Utils;
using SercosIII.SiP.Client.Jobs;

namespace DriveInventory.Drive;

/// <summary>A device that answered the S/IP browse broadcast.</summary>
public sealed record FoundDrive(
    string Ip,
    string Subnet,
    string Gateway,
    string Mac,
    string NodeId,
    string DisplayName,
    string HostName,
    byte DhcpMode,
    byte[] MacBytes,
    byte[] NodeIdBytes)
{
    public static FoundDrive From(SiPNode n) => new(
        n.IPAddress?.ToString() ?? "",
        n.Subnet?.ToString() ?? "",
        n.Gateway?.ToString() ?? "",
        Fmt(n.MACAddress?.GetAddressBytes()),
        Fmt(n.NodeIdentifier?.GetAddressBytes()),
        n.DisplayName ?? "",
        n.HostName ?? "",
        n.DHCPMode,
        n.MACAddress?.GetAddressBytes() ?? [],
        n.NodeIdentifier?.GetAddressBytes() ?? []);

    private static string Fmt(byte[]? b) => b is null ? "" : string.Join(":", b.Select(x => x.ToString("X2")));
}

public static class Discovery
{
    /// <summary>Broadcast an S/IP browse from the given adapter and collect every node that answers.</summary>
    public static List<FoundDrive> Browse(Nic nic, int timeoutMs)
    {
        using var browse = new BrowseDevices(nic.Address!.ToString(), nic.Mask!.ToString(),
            masterOnly: false, lowerSercosAddress: 0, upperSercosAddress: 511, broadcastTimeout: timeoutMs);
        browse.Begin();
        browse.End();

        var nodes = browse.FoundNodes ?? [];
        // A drive with several Ethernet ports can answer more than once; keep one entry per node identifier + IP.
        return nodes.Select(FoundDrive.From)
                    .GroupBy(d => (d.NodeId, d.Ip))
                    .Select(g => g.First())
                    .OrderBy(d => d.Ip, StringComparer.Ordinal)
                    .ToList();
    }
}
