using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Capataz.Core.Processes;

/// <summary>Ports of this machine handed to one holder at a time, until it gives them back.</summary>
public static class LocalPorts
{
    // Below the ports the systems give to outgoing connections, which could take one while its holder is not listening yet.
    private const int First = 20000;
    private const int Count = 10000;

    private static readonly HashSet<int> Held = [];

    public static int Take()
    {
        lock (Held)
        {
            // Binding to the loopback does not tell of who listens on every address.
            var used = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Select(e => e.Port).ToHashSet();
            // Not always the first one: another Capataz on the machine looks in the same range.
            var start = Random.Shared.Next(Count);
            for (var i = 0; i < Count; i++)
            {
                var port = First + ((start + i) % Count);
                if (!Held.Contains(port) && !used.Contains(port) && IsFree(port))
                {
                    Held.Add(port);
                    return port;
                }
            }
        }
        throw new InvalidOperationException($"No free port between {First} and {First + Count - 1}.");
    }

    public static void Give(int port)
    {
        lock (Held)
            Held.Remove(port);
    }

    private static bool IsFree(int port)
    {
        try
        {
            using var loopback = new TcpListener(IPAddress.Loopback, port);
            loopback.Start();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }
}
