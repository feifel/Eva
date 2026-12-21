using System.Net;
using System.Net.Sockets;

namespace Eva.Backend.Services.Processes;

/// <summary>
/// Dynamic free-port allocation for locally spawned servers (§6.6/§9: llama-server,
/// voice sidecar and any future local runtime bind to a random 127.0.0.1 port).
/// </summary>
public static class PortAllocator
{
    /// <summary>
    /// Binds port 0 on the loopback interface, reads the OS-assigned port and releases
    /// it. Standard bind-probe: a tiny TOCTOU window exists (the port could be taken
    /// between release and reuse) — acceptable for single-user localhost services; the
    /// consumer treats a failed spawn as "port busy" and can retry.
    /// </summary>
    public static int FindFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }
}
