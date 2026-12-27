using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using IntercomServer.Utils;
using IntercomServer.Utils.Audio;
using MQTTnet;

namespace IntercomServer;

[DebuggerDisplay("DeviceId = {DeviceId}, State = {State}, Configuration = {Configuration}")]
internal class Device(string topicPrefix, string deviceId)
{
    private static readonly JsonSerializerOptions JsonSerializerOptions =
        new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

    /// <summary>The topic prefix the device was found under, and is sent its commands under.</summary>
    public string TopicPrefix { get; } = topicPrefix;

    public string DeviceId { get; } = deviceId;
    public DeviceConfiguration? Configuration { get; private set; }
    public DeviceState? State { get; private set; }

    /// <summary>
    /// The format everything sent to the device is in: its advertised <c>audio_formats.out</c>,
    /// or null when it advertises none, or one the server cannot produce.
    /// </summary>
    public AudioFormat? OutputFormat => Supported(Configuration?.AudioFormats?.Out);

    /// <summary>
    /// The format of the device's microphone: its advertised <c>audio_formats.in</c>, or null when
    /// it advertises none, or one the server cannot take.
    /// </summary>
    public AudioFormat? InputFormat => Supported(Configuration?.AudioFormats?.In);

    /// <summary>The capability that makes a device an intercom, <see cref="IsIntercom"/>.</summary>
    public const string IntercomCapability = "intercom";

    /// <summary>The capability that has a device play what is broadcast, <see cref="PlaysDoorbell"/>.</summary>
    public const string PaCapability = "pa";

    /// <summary>
    /// Whether the device advertises an <c>audio_formats.in</c>, in any format: a call's audio
    /// goes from device to device, and a conversation also needs an <see cref="InputFormat"/>.
    /// </summary>
    public bool HasMicrophone => Configuration?.AudioFormats?.In != null;

    /// <summary>
    /// Whether the device advertises an <c>audio_formats.out</c>, in any format: it gets the
    /// <see cref="DeviceSwitches"/>, and the players play on it in an <see cref="OutputFormat"/>.
    /// </summary>
    public bool HasSpeaker => Configuration?.AudioFormats?.Out != null;

    /// <summary>
    /// Whether the device takes part in calls and ChatGPT conversations, and its button acts: it
    /// lists <see cref="IntercomCapability"/>, or, publishing no capabilities, has a microphone.
    /// </summary>
    public bool IsIntercom =>
        Configuration?.Capabilities is { } capabilities
            ? capabilities.Contains(IntercomCapability)
            : HasMicrophone;

    /// <summary>Whether the device can take a call: online, enabled, and an intercom.</summary>
    public bool CanTakeCall => State is { Online: true, Enabled: true } && IsIntercom;

    /// <summary>
    /// Whether the doorbell plays on the device: online and listing <see cref="PaCapability"/>,
    /// unless its state reports <c>enabled: false</c>, as a device without an Enabled switch
    /// reports none; or, publishing no capabilities, while it can take a call.
    /// </summary>
    public bool PlaysDoorbell =>
        Configuration?.Capabilities is { } capabilities
            ? State is { Online: true, Enabled: not false } && capabilities.Contains(PaCapability)
            : CanTakeCall;

    // The server's audio paths carry mono 16-bit PCM. The rates span telephony to studio audio,
    // and bound what a configuration from the network makes the server decode and hold.
    private static AudioFormat? Supported(DeviceAudioFormat? format) =>
        format is
        {
            ChannelLayout: "mono",
            SampleRate: { } sampleRate and >= 8000 and <= 192000,
            BitRate: 16,
        }
            ? new AudioFormat(AudioChannelLayout.Mono, sampleRate, 16)
            : null;

    public void ParseConfiguration(string json)
    {
        Configuration = JsonSerializer.Deserialize<DeviceConfiguration>(
            json,
            JsonSerializerOptions
        );
    }

    public void ParseState(string json)
    {
        State = JsonSerializer.Deserialize<DeviceState>(json, JsonSerializerOptions);
    }

    public async Task SetRedLed(IMqttClient client, DeviceLedAction action)
    {
        await client.PublishStringAsync(
            Topic("set/red_led"),
            JsonSerializer.Serialize(action, JsonSerializerOptions)
        );
    }

    public async Task SetGreenLed(IMqttClient client, DeviceLedAction action)
    {
        await client.PublishStringAsync(
            Topic("set/green_led"),
            JsonSerializer.Serialize(action, JsonSerializerOptions)
        );
    }

    public async Task SetRecording(IMqttClient client, bool value)
    {
        await client.PublishStringAsync(
            Topic("set/recording"),
            JsonSerializer.Serialize(value, JsonSerializerOptions)
        );
    }

    public async Task AddEndpoint(IMqttClient client, string endpoint)
    {
        await client.PublishStringAsync(Topic("set/add_endpoint"), endpoint);
    }

    public async Task RemoveEndpoint(IMqttClient client, string endpoint)
    {
        await client.PublishStringAsync(Topic("set/remove_endpoint"), endpoint);
    }

    private string Topic(string subtopic) => $"{TopicPrefix}/{DeviceId}/{subtopic}";
}
