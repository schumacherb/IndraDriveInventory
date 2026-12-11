using System.Net;
using System.Net.Sockets;

namespace DriveInventory.Net;

/// <summary>
/// Minimal S/IP UDP client for services where EAL cannot be told which adapter to use.
/// Message layout follows the S/IP spec (see philippseith/gosip, MIT): little-endian
/// header { uint32 transactionId, uint32 messageType } followed by the service payload.
/// Requests are sent to the selected adapter's subnet broadcast on UDP 35021 from a socket
/// bound to that adapter's address, so they never leave through another network card.
/// </summary>
public static class SipUdp
{
    public const int Port = 35021;
    private const uint IdentifyRequest = 93, IdentifyResponse = 94, Exception = 67;
    private static uint _txId = (uint)Random.Shared.Next(1, int.MaxValue);

    /// <summary>Ask the node with this node identifier to show its identify signal (flash LED/display).</summary>
    /// <returns>true if the node acknowledged.</returns>
    public static bool Identify(Nic nic, byte[] nodeIdentifier, int timeoutMs = 1500)
    {
        if (nodeIdentifier.Length != 6) throw new ArgumentException("Node identifier must be 6 bytes.");
        uint tx = Interlocked.Increment(ref _txId);
        var msg = new byte[8 + 6];
        BitConverter.TryWriteBytes(msg.AsSpan(0, 4), tx);
        BitConverter.TryWriteBytes(msg.AsSpan(4, 4), IdentifyRequest);
        nodeIdentifier.CopyTo(msg, 8);

        using var udp = new UdpClient(new IPEndPoint(nic.Address!, 0)) { EnableBroadcast = true };
        udp.Client.ReceiveTimeout = timeoutMs;
        // Limited broadcast (255.255.255.255) so drives on a different subnet also receive it; the socket is
        // bound to the chosen adapter's address, which makes Windows send it out of that adapter only.
        udp.Send(msg, msg.Length, new IPEndPoint(IPAddress.Broadcast, Port));

        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            IPEndPoint? from = null;
            byte[] resp;
            try { resp = udp.Receive(ref from); }
            catch (SocketException) { break; }       // timeout
            if (resp.Length < 8) continue;
            uint rtx = BitConverter.ToUInt32(resp, 0), type = BitConverter.ToUInt32(resp, 4);
            if (rtx != tx) continue;
            if (type == IdentifyResponse) return true;
            if (type == Exception) return false;
        }
        return false;
    }

    /// <summary>
    /// The drive's identify signal only lasts a few seconds, so keep re-sending it until the returned
    /// handle is disposed. Returns whether the first request was acknowledged.
    /// </summary>
    public static IDisposable IdentifyUntilStopped(Nic nic, byte[] nodeIdentifier, out bool acknowledged, int repeatMs = 3000)
    {
        acknowledged = Identify(nic, nodeIdentifier);
        var cts = new CancellationTokenSource();
        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try { await Task.Delay(repeatMs, token); } catch (OperationCanceledException) { break; }
                try { Identify(nic, nodeIdentifier, 500); } catch { /* keep trying */ }
            }
        });
        return new Stopper(cts);
    }

    private sealed class Stopper(CancellationTokenSource cts) : IDisposable
    {
        public void Dispose() { cts.Cancel(); cts.Dispose(); }
    }

    public static IPAddress Broadcast(Nic nic)
    {
        var a = nic.Address!.GetAddressBytes(); var m = nic.Mask!.GetAddressBytes();
        var b = new byte[4];
        for (int i = 0; i < 4; i++) b[i] = (byte)(a[i] | ~m[i]);
        return new IPAddress(b);
    }
}
