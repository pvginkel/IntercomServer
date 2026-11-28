using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using IntercomServer.Utils;
using IntercomTestWeb.Models;
using Microsoft.Extensions.Hosting;
using Serilog;

namespace IntercomTestWeb.Services;

// Owns the set of simulated devices (was MainWindow's _testDevices list + Devices.json persistence).
// Each device gets its own MQTT identity (SimDeviceClient) and a UDP port, opened by SimUdpEndpoints,
// whose endpoint it advertises in its configuration so the server can route audio to it.
public sealed class SimDeviceManager(
    ServerConfiguration configuration,
    EventHub hub,
    DataPaths paths,
    SimUdpEndpoints endpoints
) : IHostedService
{
    private static readonly ILogger Logger = Log.ForContext<SimDeviceManager>();

    private sealed record Handle(
        SimDevice Device,
        SimDeviceClient Client,
        UdpAudioServer Udp,
        int Port,
        AudioBridge Bridge
    )
    {
        // Whether the device advertises its pod endpoint (SimUdpEndpoints); persisted in Devices.json.
        public bool PodEndpoint { get; set; }
    }

    private readonly ConcurrentDictionary<string, Handle> _handles =
        new(StringComparer.OrdinalIgnoreCase);

    public bool IsSimDevice(string id) => _handles.ContainsKey(id);

    // The audio bridge for a simulated device, or null if it is unknown — used by the
    // /ws/audio/{simDeviceId} endpoint to attach a browser audio connection.
    public AudioBridge? GetAudioBridge(string id) =>
        _handles.TryGetValue(id, out var handle) ? handle.Bridge : null;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var config in LoadConfigurations())
        {
            // Register the id synchronously (so the control client can filter it) before kicking off
            // the connect in the background — a broker that is briefly unavailable must not block
            // host startup.
            var handle = CreateHandle(config.DeviceId, config.PodEndpoint);

            _ = ConnectInBackground(handle);
        }

        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        foreach (var handle in _handles.Values)
            await DisposeHandle(handle);

        _handles.Clear();
    }

    public IReadOnlyList<SimDeviceEntry> Snapshot() => _handles.Values.Select(Entry).ToList();

    public async Task<SimDeviceEntry> AddAsync()
    {
        var handle = CreateHandle(GenerateDeviceId(), podEndpoint: false);

        try
        {
            await handle.Client.ConnectAsync();
        }
        catch
        {
            _handles.TryRemove(handle.Device.DeviceId, out _);
            await DisposeHandle(handle);
            throw;
        }

        SaveConfigurations();

        BroadcastConfiguration(handle);
        BroadcastState(handle.Device);

        return Entry(handle);
    }

    // Switches the device between its pod endpoint and the advertised address, and republishes its
    // configuration so the server picks up the new endpoint. A conversation reads the endpoint when it
    // starts, so switch between calls.
    public async Task SetPodEndpointAsync(string id, bool enabled)
    {
        if (!_handles.TryGetValue(id, out var handle))
            throw new InvalidOperationException($"Unknown simulated device '{id}'");

        if (!endpoints.HasPodEndpoint)
        {
            throw new InvalidOperationException(
                "Simulated devices have no separate pod endpoint without SIM_ADVERTISE_HOST"
            );
        }

        if (handle.PodEndpoint == enabled)
            return;

        handle.PodEndpoint = enabled;
        handle.Device.Endpoint = endpoints.Advertised(handle.Port, enabled);

        Logger.Information(
            "Sim device {Device} now advertises {Endpoint}",
            id,
            handle.Device.Endpoint
        );

        await handle.Client.RepublishConfiguration();

        SaveConfigurations();

        BroadcastConfiguration(handle);
    }

    public async Task RemoveAsync(string id)
    {
        if (!_handles.TryRemove(id, out var handle))
            return;

        try
        {
            await handle.Client.RemoveDevice();
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to clear retained topics for sim device {Device}", id);
        }

        await DisposeHandle(handle);

        SaveConfigurations();

        hub.Broadcast(new DeviceRemovedMessage("sim", id));
    }

    public Task SendActionAsync(string id, string action)
    {
        if (!_handles.TryGetValue(id, out var handle))
            throw new InvalidOperationException($"Unknown simulated device '{id}'");

        var deviceAction = action switch
        {
            "click" => DeviceAction.Click,
            "long_click" => DeviceAction.LongClick,
            _ => throw new ArgumentOutOfRangeException(nameof(action), action, "Unknown action"),
        };

        return handle.Client.SendActionAsync(deviceAction);
    }

    private Handle CreateHandle(string deviceId, bool podEndpoint)
    {
        var (udp, port) = endpoints.Open();

        var device = new SimDevice(deviceId, endpoints.Advertised(port, podEndpoint));

        var client = new SimDeviceClient(device, configuration);

        device.StateChanged += (_, _) => BroadcastState(device);

        // The bridge subscribes to the UDP server's Data event for downlink audio; it stays idle until
        // a browser attaches over /ws/audio/{deviceId}.
        var bridge = new AudioBridge(device, udp);

        var handle = new Handle(device, client, udp, port, bridge)
        {
            PodEndpoint = podEndpoint && endpoints.HasPodEndpoint,
        };
        _handles[deviceId] = handle;
        return handle;
    }

    private SimDeviceEntry Entry(Handle handle) =>
        new(
            handle.Device.DeviceId,
            handle.Device.GetConfiguration(),
            handle.Device.GetState(),
            handle.Device.RedLed,
            handle.Device.GreenLed,
            endpoints.HasPodEndpoint ? handle.PodEndpoint : null
        );

    private void BroadcastConfiguration(Handle handle) =>
        hub.Broadcast(
            new DeviceConfigMessage(
                "sim",
                handle.Device.DeviceId,
                handle.Device.GetConfiguration(),
                endpoints.HasPodEndpoint ? handle.PodEndpoint : null
            )
        );

    private void BroadcastState(SimDevice device) =>
        hub.Broadcast(
            new DeviceStateMessage(
                "sim",
                device.DeviceId,
                device.GetState(),
                device.RedLed,
                device.GreenLed
            )
        );

    private async Task ConnectInBackground(Handle handle)
    {
        try
        {
            await handle.Client.ConnectAsync();

            BroadcastConfiguration(handle);
            BroadcastState(handle.Device);
        }
        catch (Exception ex)
        {
            Logger.Error(
                ex,
                "Failed to connect sim device {Device} at startup",
                handle.Device.DeviceId
            );
        }
    }

    private async Task DisposeHandle(Handle handle)
    {
        // Dispose the bridge first so it unsubscribes from the UDP server and stops its pump before
        // the socket goes away.
        await handle.Bridge.DisposeAsync();
        await handle.Client.DisposeAsync();
        endpoints.Release(handle.Udp, handle.Port);
    }

    private List<IntercomClientConfiguration> LoadConfigurations()
    {
        try
        {
            if (File.Exists(paths.DevicesFile))
            {
                using var stream = File.OpenRead(paths.DevicesFile);
                return JsonSerializer.Deserialize<List<IntercomClientConfiguration>>(
                        stream,
                        IntercomJson.Options
                    ) ?? [];
            }
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to read {Path}; starting with no sim devices", paths.DevicesFile);
        }

        return [];
    }

    private void SaveConfigurations()
    {
        try
        {
            var configurations = _handles
                .Values.Select(h => new IntercomClientConfiguration(
                    h.Device.DeviceId,
                    null,
                    null,
                    h.PodEndpoint
                ))
                .ToList();

            using var stream = File.Create(paths.DevicesFile);
            JsonSerializer.Serialize(stream, configurations, IntercomJson.Options);
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to write {Path}", paths.DevicesFile);
        }
    }

    private string GenerateDeviceId()
    {
        while (true)
        {
            var sb = new StringBuilder("0x");
            for (var i = 0; i < 8; i++)
                sb.Append($"{Random.Shared.Next(256):x2}");

            var id = sb.ToString();
            if (!_handles.ContainsKey(id))
                return id;
        }
    }
}
