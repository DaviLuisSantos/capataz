using System.Net;
using System.Net.Sockets;
using Capataz.Server;

namespace Capataz.Tests;

/// <summary>A second server must give up before it opens the database of the one already running.</summary>
public class PortGuardTests
{
    [Fact]
    public void A_port_in_use_is_reported_and_a_free_one_is_not()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;

        Assert.Equal(endpoint, PortGuard.FirstInUse([endpoint]));

        listener.Stop();
        Assert.Null(PortGuard.FirstInUse([endpoint]));
    }
}
