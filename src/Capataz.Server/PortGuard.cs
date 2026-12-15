using System.Net;
using System.Net.Sockets;

namespace Capataz.Server;

/// <summary>Tells whether another server already holds the port, before this one opens the data directory.</summary>
public static class PortGuard
{
    /// <summary>The first endpoint that cannot be bound because it is in use; null when all are free.</summary>
    public static IPEndPoint? FirstInUse(IEnumerable<IPEndPoint> endpoints)
    {
        foreach (var endpoint in endpoints)
        {
            var listener = new TcpListener(endpoint);
            try
            {
                if (OperatingSystem.IsWindows())
                    listener.ExclusiveAddressUse = true;
                listener.Start();
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
            {
                return endpoint;
            }
            catch (SocketException)
            {
                // Not a busy port (an address this machine lacks, for one): Kestrel reports it better.
            }
            finally
            {
                listener.Stop();
            }
        }
        return null;
    }
}
