using System.Net;
using System.Net.Sockets;
using Eva.Backend.Services.Processes;

namespace Eva.Tests;

/// <summary>
/// <see cref="PortAllocator"/> (§6.6/§9: every locally spawned server binds a dynamic
/// free loopback port). Pure socket work — no child processes involved.
/// </summary>
public sealed class PortAllocatorTests
{
    [Fact]
    public void FindFreePort_ReturnsEphemeralPort_ThatIsActuallyBindable()
    {
        var port = PortAllocator.FindFreePort();

        Assert.InRange(port, 1024, 65_534);

        // The allocated port must be free for our own use immediately afterwards.
        using var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start(); // must not throw
        listener.Stop();
    }

    [Fact]
    public void TwoConsecutiveAllocations_Differ()
    {
        var first = PortAllocator.FindFreePort();
        var second = PortAllocator.FindFreePort();

        Assert.NotEqual(first, second);
    }
}
