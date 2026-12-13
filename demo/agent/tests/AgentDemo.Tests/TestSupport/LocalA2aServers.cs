using System.Net;
using System.Net.Sockets;
using AgentDemo.Core.A2a;

namespace AgentDemo.Tests.TestSupport;

/// <summary>Local A2A servers for tests.</summary>
public static class LocalA2aServers
{
    private const int MaximumAttempts = 5;

    /// <summary>
    /// Creates (with <paramref name="createForBaseUrl"/>, given the base address) and starts a server on a free local port.
    /// The free port can be taken by a parallel test between the probe and the start: then another port is tried.
    /// </summary>
    public static async Task<(A2aServer Server, string BaseUrl)> StartAsync(Func<string, A2aServer> createForBaseUrl)
    {
        for (var attempt = 1; ; attempt++)
        {
            var baseUrl = $"http://localhost:{FreePort()}";
            var server = createForBaseUrl(baseUrl);
            try
            {
                server.Start();
                return (server, baseUrl);
            }
            catch (InvalidOperationException) when (attempt < MaximumAttempts)
            {
                await server.DisposeAsync();
            }
        }
    }

    /// <summary>A local port that was free a moment ago.</summary>
    public static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }
}
