using System.Text.Json.Nodes;

namespace IntercomServer.Tests.Harness;

/// <summary>
/// A device's switches as Home Assistant meets them, "Ambient sound" with its "Ambient track"
/// sensor and "Occasional sounds": the topics the server publishes their discovery, their state
/// and its status on, and those the switches' commands go to. They and the JSON on them are
/// written out here, field by field, because they are Home Assistant's wire contract.
/// </summary>
internal static class HomeAssistant
{
    public const string StatusTopic = "intercom/server/status";

    public static string StateTopic(string deviceId) => $"intercom/server/devices/{deviceId}/state";

    public static string CommandTopic(string deviceId) => $"intercom/server/devices/{deviceId}/set/ambient";

    public static string SwitchTopic(string deviceId) => $"homeassistant/switch/intercom_server/{deviceId}_ambient_sound/config";

    public static string SensorTopic(string deviceId) => $"homeassistant/sensor/intercom_server/{deviceId}_ambient_track/config";

    public static string OccasionalCommandTopic(string deviceId) => $"intercom/server/devices/{deviceId}/set/occasional_sounds";

    public static string OccasionalSwitchTopic(string deviceId) =>
        $"homeassistant/switch/intercom_server/{deviceId}_occasional_sounds/config";

    /// <summary>
    /// The state of a device whose ambient sound is off, no track in it and the sensor empty, and
    /// whose occasional sounds are <paramref name="occasionalSounds"/>.
    /// </summary>
    public static JsonObject Off(string occasionalSounds = "ON") =>
        new() { ["ambient"] = "OFF", ["occasional_sounds"] = occasionalSounds };

    public static JsonObject On(string track, string occasionalSounds = "ON") =>
        new() { ["ambient"] = "ON", ["track"] = track, ["occasional_sounds"] = occasionalSounds };

    /// <summary>Turns the device's "Ambient sound" switch <paramref name="command"/>, <c>ON</c> or <c>OFF</c>, as Home Assistant does.</summary>
    public static Task SwitchAsync(this ServerHarness harness, string deviceId, string command, bool retain = false) =>
        harness.PublishAsync(CommandTopic(deviceId), command, retain);

    /// <summary>
    /// Turns the "Occasional sounds" switch of the device <paramref name="deviceId"/>, which the
    /// server knows, <paramref name="command"/>, as Home Assistant does, and returns once the
    /// server has published it: a speaker drawn from then on is drawn by it.
    /// </summary>
    public static async Task SwitchOccasionalAsync(this ServerHarness harness, string deviceId, string command)
    {
        await using var observer = await MqttObserver.SubscribeAsync(harness.Broker, StateTopic(deviceId));
        await harness.PublishAsync(OccasionalCommandTopic(deviceId), command);
        while (true)
        {
            var state = await observer.NextAsync();
            if (state.Payload.Length > 0 && (string?)JsonNode.Parse(state.Payload)!["occasional_sounds"] == command)
                return;
        }
    }

    /// <summary>The discovery of the device's "Ambient sound" switch, on the page of <paramref name="uniqueId"/>.</summary>
    public static JsonObject SwitchDiscovery(TestDevice device, string uniqueId)
    {
        var discovery = Discovery(device, uniqueId, "Ambient sound", "ambient_sound");
        discovery["command_topic"] = CommandTopic(device.DeviceId);
        discovery["payload_on"] = "ON";
        discovery["payload_off"] = "OFF";
        discovery["value_template"] = "{{ value_json.ambient }}";
        return discovery;
    }

    /// <summary>The discovery of the device's "Occasional sounds" switch, on the page of <paramref name="uniqueId"/>.</summary>
    public static JsonObject OccasionalSwitchDiscovery(TestDevice device, string uniqueId)
    {
        var discovery = Discovery(device, uniqueId, "Occasional sounds", "occasional_sounds");
        discovery["command_topic"] = OccasionalCommandTopic(device.DeviceId);
        discovery["payload_on"] = "ON";
        discovery["payload_off"] = "OFF";
        discovery["value_template"] = "{{ value_json.occasional_sounds }}";
        return discovery;
    }

    /// <summary>The discovery of the device's "Ambient track" sensor, on the page of <paramref name="uniqueId"/>.</summary>
    public static JsonObject SensorDiscovery(TestDevice device, string uniqueId)
    {
        var discovery = Discovery(device, uniqueId, "Ambient track", "ambient_track");
        discovery["value_template"] = "{{ value_json.track | default('') }}";
        return discovery;
    }

    // The device's availability reads its state as the firmware's own entities read it,
    // github:pvginkel/esp-libs esp-mqtt-support/src/MQTTConnection.cpp: the template, true as the
    // payload available, and every side's availability together. False, as the payload not
    // available, is the server's own: Home Assistant ignores an availability payload that
    // matches neither.
    private static JsonObject Discovery(TestDevice device, string uniqueId, string name, string objectId) =>
        new()
        {
            ["name"] = name,
            ["unique_id"] = $"intercom_server_{device.DeviceId}_{objectId}",
            ["state_topic"] = StateTopic(device.DeviceId),
            ["availability"] = new JsonArray(
                new JsonObject
                {
                    ["topic"] = StatusTopic,
                    ["payload_available"] = "online",
                    ["payload_not_available"] = "offline",
                },
                new JsonObject
                {
                    ["topic"] = $"{device.Prefix}/{device.DeviceId}/state",
                    ["value_template"] = "{{ value_json.online }}",
                    ["payload_available"] = true,
                    ["payload_not_available"] = false,
                }
            ),
            ["availability_mode"] = "all",
            ["device"] = new JsonObject { ["identifiers"] = new JsonArray(uniqueId) },
        };
}
