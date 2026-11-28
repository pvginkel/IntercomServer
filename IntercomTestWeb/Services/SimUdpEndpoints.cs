using System.Net;
using System.Net.Sockets;
using IntercomServer.Utils;
using Serilog;

namespace IntercomTestWeb.Services;

// Opens each simulated device's UDP socket and decides the endpoint it advertises in its MQTT
// configuration, the address the server and the real devices send its downlink audio to.
//
// By default, as the WPF app did: an ephemeral port, advertised at this host's first network address.
// That works where the devices can reach this host's own address. A pod behind a load balancer is
// not such a host: the LAN cannot route to the pod network, so a real device's audio never arrives.
// For that, SIM_ADVERTISE_HOST names the address to advertise (a hostname, resolved to IPv4 once at
// startup, or an IP), and SIM_UDP_PORTS the fixed ports the load balancer publishes ("5101-5104",
// or a comma-separated list of ports and ranges). Each device takes the first free port of the pool.
public sealed class SimUdpEndpoints
{
    private static readonly ILogger Logger = Log.ForContext<SimUdpEndpoints>();

    private readonly IPAddress _address;
    private readonly int[]? _pool;
    private readonly string? _poolSpec;
    private readonly HashSet<int> _inUse = [];
    private readonly object _syncRoot = new();

    public SimUdpEndpoints()
    {
        var host = Env.Str("SIM_ADVERTISE_HOST");
        _poolSpec = Env.Str("SIM_UDP_PORTS");

        if (string.IsNullOrEmpty(host) != string.IsNullOrEmpty(_poolSpec))
        {
            throw new InvalidOperationException(
                "SIM_ADVERTISE_HOST and SIM_UDP_PORTS go together: set both, or neither"
            );
        }

        if (string.IsNullOrEmpty(host))
        {
            _address = NetworkUtils.GetNetworkIPAddresses().FirstOrDefault() ?? IPAddress.Loopback;
            return;
        }

        _address = Resolve(host);
        _pool = ParsePool(_poolSpec!);

        Logger.Information(
            "Simulated devices advertise {Address} ({Host}) on UDP ports {Ports}",
            _address,
            host,
            _poolSpec
        );
    }

    // Opens the socket for a new simulated device and returns it with the endpoint to advertise.
    // Throws when every port of SIM_UDP_PORTS is taken.
    public (UdpAudioServer Udp, IPEndPoint Advertised) Open()
    {
        if (_pool == null)
        {
            var ephemeral = new UdpAudioServer(0);
            return (ephemeral, new IPEndPoint(_address, ephemeral.LocalEndPoint.Port));
        }

        lock (_syncRoot)
        {
            foreach (var port in _pool)
            {
                if (_inUse.Contains(port))
                    continue;

                UdpAudioServer udp;
                try
                {
                    udp = new UdpAudioServer(port);
                }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
                {
                    Logger.Warning("UDP port {Port} is taken by another process; skipping it", port);
                    continue;
                }

                _inUse.Add(port);
                return (udp, new IPEndPoint(_address, port));
            }
        }

        throw new InvalidOperationException(
            $"Every UDP port of SIM_UDP_PORTS ({_poolSpec}) is in use: remove a simulated device, "
                + "or publish more ports and add them to SIM_UDP_PORTS"
        );
    }

    // Returns a closed device's port to the pool.
    public void Release(UdpAudioServer udp, int port)
    {
        udp.Dispose();

        if (_pool == null)
            return;

        lock (_syncRoot)
        {
            _inUse.Remove(port);
        }
    }

    private static IPAddress Resolve(string host)
    {
        if (IPAddress.TryParse(host, out var literal))
            return literal;

        var address = Dns.GetHostAddresses(host)
            .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);

        return address
            ?? throw new InvalidOperationException(
                $"SIM_ADVERTISE_HOST '{host}' has no IPv4 address"
            );
    }

    private static int[] ParsePool(string spec)
    {
        var ports = new List<int>();

        foreach (var part in spec.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var bounds = part.Split('-', StringSplitOptions.TrimEntries);
            if (
                bounds.Length is < 1 or > 2
                || !int.TryParse(bounds[0], out var first)
                || !int.TryParse(bounds[^1], out var last)
                || first is < 1 or > 65535
                || last < first
                || last > 65535
            )
            {
                throw new InvalidOperationException(
                    $"SIM_UDP_PORTS '{spec}': '{part}' is not a port or a range of ports"
                );
            }

            for (var port = first; port <= last; port++)
            {
                if (!ports.Contains(port))
                    ports.Add(port);
            }
        }

        return ports.Count > 0
            ? ports.ToArray()
            : throw new InvalidOperationException($"SIM_UDP_PORTS '{spec}' names no port");
    }
}
