using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using MQTTnet;
using MQTTnet.Protocol;
using Serilog;

namespace IntercomServer;

/// <summary>
/// What Home Assistant shows, through MQTT discovery, on the page of each device that advertises
/// an <c>audio_formats.out</c> (<see cref="Device.HasSpeaker"/>): the "Ambient sound" switch,
/// which starts and stops the ambient sound, the "Ambient track" sensor, and the "Occasional
/// sounds" switch, which says whether the occasional player may draw the device and is a setting
/// the server keeps (<see cref="ServerSettings.OccasionalSoundsOn"/>). Their discovery goes out,
/// retained, as the server reads such a device's configuration, and is emptied as it reads one
/// that advertises no <c>out</c> and when the device is removed. The state all three read goes
/// out, retained, on <c>intercom/server/devices/&lt;device_id&gt;/state</c> as the device's
/// playback's sound begins and as the playback ends, whatever started or stopped it, as a start
/// from the switch is refused, and as the occasional sounds are switched. The switches' <c>ON</c>
/// and <c>OFF</c> come on <c>…/set/ambient</c> and <c>…/set/occasional_sounds</c>. The entities
/// are available while the server's <see cref="Server.StatusTopic"/> and the device's own state
/// say both are online. Every publication goes out in turn, from a task of the switches' own, with
/// what holds when it goes, so the last one out holds what holds now, and none holds up the
/// server's messages.
/// </summary>
internal sealed class DeviceSwitches : IHostedService
{
    private static readonly ILogger Logger = Log.ForContext<DeviceSwitches>();

    /// <summary>The topics the "Ambient sound" switches' commands come on, one per device.</summary>
    public const string AmbientCommandFilter = "intercom/server/devices/+/set/ambient";

    /// <summary>The topics the "Occasional sounds" switches' commands come on, one per device.</summary>
    public const string OccasionalCommandFilter = "intercom/server/devices/+/set/occasional_sounds";

    // The node id of every discovery topic the server publishes. The firmware empties, on every
    // connect, each retained discovery config under its own node id, its device id, that it did
    // not publish itself.
    private const string NodeId = "intercom_server";

    private readonly IMqttClient _client;
    private readonly DeviceManager _devices;
    private readonly AmbientPlayer _player;
    private readonly ServerSettings _settings;

    // Each publication, by device id; Discover also publishes, or empties, the discovery.
    private readonly Channel<(string DeviceId, bool Discover)> _publications =
        Channel.CreateUnbounded<(string, bool)>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Task _publishing;

    public DeviceSwitches(IMqttClient client, DeviceManager devices, AmbientPlayer player, ServerSettings settings)
    {
        _client = client;
        _devices = devices;
        _player = player;
        _settings = settings;

        player.PlayingChanged += (_, e) => Publish(e.Device.DeviceId, discover: false);
        devices.DeviceRemoved += (_, e) => Publish(e.Device.DeviceId, discover: true);

        _publishing = Task.Run(PublishAllAsync);
    }

    public static string StateTopic(string deviceId) => $"intercom/server/devices/{deviceId}/state";

    private static string AmbientCommandTopic(string deviceId) => $"intercom/server/devices/{deviceId}/set/ambient";

    private static string OccasionalCommandTopic(string deviceId) => $"intercom/server/devices/{deviceId}/set/occasional_sounds";

    private static string AmbientSwitchTopic(string deviceId) => $"homeassistant/switch/{NodeId}/{deviceId}_ambient_sound/config";

    private static string AmbientSensorTopic(string deviceId) => $"homeassistant/sensor/{NodeId}/{deviceId}_ambient_track/config";

    private static string OccasionalSwitchTopic(string deviceId) => $"homeassistant/switch/{NodeId}/{deviceId}_occasional_sounds/config";

    Task IHostedService.StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// Publishes what is still to go out, and nothing after it. Hosted services stop in reverse,
    /// so this runs once every playback has ended, and before the server disconnects.
    /// </summary>
    async Task IHostedService.StopAsync(CancellationToken cancellationToken)
    {
        _publications.Writer.Complete();
        await _publishing.WaitAsync(cancellationToken);
    }

    /// <summary>
    /// Publishes the discovery and the state of <paramref name="device"/>, its ambient sound off as
    /// the server has just found it, or as its playback has it when the server re-read its
    /// configuration, and its occasional sounds as the settings have them; or empties them, as its
    /// configuration advertises no <c>out</c>, which an earlier one may have.
    /// </summary>
    public void HandleConfiguration(Device device) => Publish(device.DeviceId, discover: true);

    /// <summary>
    /// Starts or stops the ambient sound on the device <paramref name="deviceId"/>, as the switch's
    /// <c>ON</c> or <c>OFF</c> asks, without waiting for either.
    /// </summary>
    public void HandleAmbientCommand(string deviceId, MqttApplicationMessage message)
    {
        if (Commanded("ambient", deviceId, message) is not (var device, var on))
            return;

        _ = on ? StartAsync(device) : _player.StopAsync(device);
    }

    /// <summary>
    /// Sets whether the occasional player may draw the device <paramref name="deviceId"/>, as the
    /// switch's <c>ON</c> or <c>OFF</c> asks, and publishes it once the settings keep it.
    /// </summary>
    public async Task HandleOccasionalCommandAsync(
        string deviceId,
        MqttApplicationMessage message,
        CancellationToken cancellationToken
    )
    {
        if (Commanded("occasional sounds", deviceId, message) is not (_, var on))
            return;

        await _settings.SetOccasionalSoundsAsync(deviceId, on, cancellationToken);
        Publish(deviceId, discover: false);
    }

    // The device a command of its switch `kind` is for, and whether it is ON, or null for one to
    // ignore. A retained command is one the broker kept from before the server subscribed: it
    // would start a sound, or set the setting over whatever was set since, at each subscribe.
    private (Device Device, bool On)? Commanded(string kind, string deviceId, MqttApplicationMessage message)
    {
        var command = message.ConvertPayloadToString();

        if (message.Retain)
        {
            Logger.Information("Ignoring the retained {Switch} command {Command} for device {Device}", kind, command, deviceId);
            return null;
        }

        if (!_devices.TryGet(deviceId, out var device))
        {
            Logger.Warning(
                "Ignoring the {Switch} command {Command} for device {Device}, which the server does not know",
                kind,
                command,
                deviceId
            );
            return null;
        }

        if (command is not ("ON" or "OFF"))
        {
            Logger.Warning("Ignoring the unknown {Switch} command {Command} for device {Device}", kind, command, deviceId);
            return null;
        }

        Logger.Information("Received the {Switch} command {Command} for device {Device}", kind, command, deviceId);
        return (device, command == "ON");
    }

    private async Task StartAsync(Device device)
    {
        AmbientResult? result = null;
        try
        {
            result = await _player.StartAsync(device, null, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "The switch could not start the ambient sound on device {Device}", device.DeviceId);
        }

        // Home Assistant shows the switch as the state it is sent, so a refused start says it is off.
        if (result?.Track == null)
            Publish(device.DeviceId, discover: false);
    }

    // Once the switches have stopped, at the server's shutdown, the writer refuses what comes after.
    private void Publish(string deviceId, bool discover) => _publications.Writer.TryWrite((deviceId, discover));

    private async Task PublishAllAsync()
    {
        await foreach (var (deviceId, discover) in _publications.Reader.ReadAllAsync())
        {
            try
            {
                await PublishAsync(deviceId, discover);
            }
            catch (Exception ex)
            {
                // A device's next configuration, which the broker sends again at every
                // reconnect, publishes all of it again.
                Logger.Warning(ex, "Could not publish the switches of device {Device}", deviceId);
            }
        }
    }

    private async Task PublishAsync(string deviceId, bool discover)
    {
        var discoverable = Discoverable(deviceId);

        if (discover)
        {
            if (discoverable is not (var device, var uniqueId))
            {
                Logger.Information("Removing the switches of device {Device}", deviceId);
                await PublishRetainedAsync(AmbientSwitchTopic(deviceId), "");
                await PublishRetainedAsync(AmbientSensorTopic(deviceId), "");
                await PublishRetainedAsync(OccasionalSwitchTopic(deviceId), "");
                await PublishRetainedAsync(StateTopic(deviceId), "");
                return;
            }

            await PublishRetainedAsync(AmbientSwitchTopic(deviceId), AmbientSwitchDiscovery(device, uniqueId).ToJsonString());
            await PublishRetainedAsync(AmbientSensorTopic(deviceId), AmbientSensorDiscovery(device, uniqueId).ToJsonString());
            await PublishRetainedAsync(OccasionalSwitchTopic(deviceId), OccasionalSwitchDiscovery(device, uniqueId).ToJsonString());
        }

        if (discoverable is (var playing, _))
        {
            var state = _player.Playing(playing) is { } track
                ? new JsonObject { ["ambient"] = "ON", ["track"] = track }
                : new JsonObject { ["ambient"] = "OFF" };
            state["occasional_sounds"] = _settings.OccasionalSoundsOn(deviceId) ? "ON" : "OFF";
            await PublishRetainedAsync(StateTopic(deviceId), state.ToJsonString());
        }
    }

    // The device of the id, while it is known and advertises an out, and the unique_id of its
    // configuration, which puts its entities on its page.
    private (Device Device, string UniqueId)? Discoverable(string deviceId)
    {
        if (!_devices.TryGet(deviceId, out var device) || !device.HasSpeaker)
            return null;

        if (device.Configuration?.UniqueId is not { Length: > 0 } uniqueId)
        {
            Logger.Warning("Device {Device} has no unique_id, so it gets no switches", deviceId);
            return null;
        }

        return (device, uniqueId);
    }

    private static JsonObject AmbientSwitchDiscovery(Device device, string uniqueId) =>
        SwitchDiscovery(device, uniqueId, "Ambient sound", "ambient_sound", AmbientCommandTopic(device.DeviceId), "ambient");

    private static JsonObject OccasionalSwitchDiscovery(Device device, string uniqueId) =>
        SwitchDiscovery(
            device,
            uniqueId,
            "Occasional sounds",
            "occasional_sounds",
            OccasionalCommandTopic(device.DeviceId),
            "occasional_sounds"
        );

    // A switch that reads ON or OFF in the state's `member`.
    private static JsonObject SwitchDiscovery(
        Device device,
        string uniqueId,
        string name,
        string objectId,
        string commandTopic,
        string member
    )
    {
        var discovery = Discovery(device, uniqueId, name, objectId);
        discovery["command_topic"] = commandTopic;
        discovery["payload_on"] = "ON";
        discovery["payload_off"] = "OFF";
        discovery["value_template"] = $"{{{{ value_json.{member} }}}}";
        return discovery;
    }

    private static JsonObject AmbientSensorDiscovery(Device device, string uniqueId)
    {
        var discovery = Discovery(device, uniqueId, "Ambient track", "ambient_track");
        // The off state has no track, and the sensor is then empty.
        discovery["value_template"] = "{{ value_json.track | default('') }}";
        return discovery;
    }

    // What the switches and the sensor share: the device's page, its state topic, and availability
    // while both the server and the device are online.
    private static JsonObject Discovery(Device device, string uniqueId, string name, string objectId) =>
        new()
        {
            ["name"] = name,
            ["unique_id"] = $"{NodeId}_{device.DeviceId}_{objectId}",
            ["state_topic"] = StateTopic(device.DeviceId),
            ["availability"] = new JsonArray(
                new JsonObject
                {
                    ["topic"] = Server.StatusTopic,
                    ["payload_available"] = Server.Online,
                    ["payload_not_available"] = Server.Offline,
                },
                // Read as the firmware's own entities read it. Home Assistant takes a payload
                // setting as text, true as "True", which is how its template renders the state's
                // online; a payload that matches neither setting leaves the availability as it was.
                new JsonObject
                {
                    ["topic"] = $"{device.TopicPrefix}/{device.DeviceId}/state",
                    ["value_template"] = "{{ value_json.online }}",
                    ["payload_available"] = true,
                    ["payload_not_available"] = false,
                }
            ),
            ["availability_mode"] = "all",
            ["device"] = new JsonObject { ["identifiers"] = new JsonArray(uniqueId) },
        };

    private Task PublishRetainedAsync(string topic, string payload) =>
        _client.PublishAsync(
            new MqttApplicationMessageBuilder()
                .WithTopic(topic)
                .WithPayload(payload)
                .WithRetainFlag()
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                .Build()
        );
}
