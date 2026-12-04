using System.Net;
using System.Net.Sockets;
using IntercomServer.Tests.Harness;
using IntercomServer.Utils;

namespace IntercomServer.Tests;

/// <summary>
/// The UDP audio server's receive loop ends at its disposal, and anything else that ends it is
/// logged as an error naming its port, since no device's microphone reaches the server after it.
/// </summary>
public sealed class UdpAudioServerTests
{
    [Fact]
    public async Task A_receive_loop_ended_by_a_consumer_that_throws_is_logged_as_an_error()
    {
        using var log = ServerLog.Capture();
        using var server = new UdpAudioServer(0);
        server.Data += (_, _) => throw new InvalidOperationException("The consumer failed.");
        using var device = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));

        await device.SendAsync(
            new byte[] { 0, 0, 0, 1, 0, 0 },
            new IPEndPoint(IPAddress.Loopback, server.LocalEndPoint.Port),
            TestContext.Current.CancellationToken
        );

        await log.LoggedAsync<UdpAudioServer>(
            $"The UDP audio server on port {server.LocalEndPoint.Port} stopped receiving; no device's microphone reaches the server until it restarts"
        );
    }
}
