using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using IntercomServer.Tests.Harness;
using Microsoft.Extensions.DependencyInjection;

namespace IntercomServer.Tests;

/// <summary>
/// The "Ambient sound" switch and the "Ambient track" sensor, as Home Assistant meets them over
/// the broker, and the "Occasional sounds" switch beside them. Each device that advertises an
/// <c>audio_formats.out</c> gets all three, retained, on its own page, its ambient sound off and
/// its occasional sounds on as the server finds it, whatever capabilities it lists, and a
/// configuration that advertises none empties them. The switch's <c>ON</c> and <c>OFF</c> start and
/// stop the ambient sound, heard at the device's UDP listener, and the state follows the playback
/// whatever starts or ends it. A retained command is ignored, and a refused start leaves the
/// switch off. The server says it is online, and offline by its will or at a clean stop, and a
/// removed device's switches and sensor are emptied. What the "Occasional sounds" switch does is
/// <c>OccasionalSwitchTests</c>'.
/// </summary>
public sealed class AmbientSwitchTests
{
    private static readonly TimeSpan TrackLength = TimeSpan.FromSeconds(1);

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Each_device_that_advertises_an_out_gets_its_retained_switches_and_sensor_on_its_own_page_as_it_is_found_and_one_that_advertises_none_has_them_emptied()
    {
        await using var harness = await ServerHarness.StartAsync();
        var observer = await harness.ObserveAsync("homeassistant/#", "intercom/server/devices/#");
        var intercom = await harness.AddDeviceAsync("0x0a0001");
        await intercom.ComeOnlineAsync();
        var noOut = await harness.AddDeviceAsync("0x0a0002");
        var noOutConfiguration = noOut.DefaultConfiguration();
        noOutConfiguration["audio_formats"]!.AsObject().Remove("out");
        await noOut.PublishConfigurationAsync(noOutConfiguration);
        await noOut.PublishStateAsync();
        var toilet = await harness.AddDeviceAsync("0x0b0001", DeviceApi.ToiletPrefix);
        // A server that stopped without its shutdown left the switch on.
        await harness.PublishAsync(
            HomeAssistant.StateTopic(toilet.DeviceId),
            HomeAssistant.On("Rain").ToJsonString(),
            retain: true
        );
        await toilet.PublishConfigurationAsync(DeviceApi.ToiletConfiguration(toilet));
        await toilet.PublishStateAsync();

        // Each device's messages come in the order the server publishes them; the devices' interleave.
        var messages = new List<ObservedMessage>();
        while (messages.Count < 13)
            messages.Add(await observer.NextAsync());
        AssertMessages(
            messages,
            intercom,
            (HomeAssistant.SwitchTopic(intercom.DeviceId), HomeAssistant.SwitchDiscovery(intercom, intercom.DeviceId)),
            (HomeAssistant.SensorTopic(intercom.DeviceId), HomeAssistant.SensorDiscovery(intercom, intercom.DeviceId)),
            (HomeAssistant.OccasionalSwitchTopic(intercom.DeviceId), HomeAssistant.OccasionalSwitchDiscovery(intercom, intercom.DeviceId)),
            (HomeAssistant.StateTopic(intercom.DeviceId), HomeAssistant.Off())
        );
        AssertMessages(
            messages,
            noOut,
            (HomeAssistant.SwitchTopic(noOut.DeviceId), null),
            (HomeAssistant.SensorTopic(noOut.DeviceId), null),
            (HomeAssistant.OccasionalSwitchTopic(noOut.DeviceId), null),
            (HomeAssistant.StateTopic(noOut.DeviceId), null)
        );
        var uniqueId = DeviceApi.UniqueId(toilet);
        AssertMessages(
            messages,
            toilet,
            (HomeAssistant.StateTopic(toilet.DeviceId), HomeAssistant.On("Rain")),
            (HomeAssistant.SwitchTopic(toilet.DeviceId), HomeAssistant.SwitchDiscovery(toilet, uniqueId)),
            (HomeAssistant.SensorTopic(toilet.DeviceId), HomeAssistant.SensorDiscovery(toilet, uniqueId)),
            (HomeAssistant.OccasionalSwitchTopic(toilet.DeviceId), HomeAssistant.OccasionalSwitchDiscovery(toilet, uniqueId)),
            (HomeAssistant.StateTopic(toilet.DeviceId), HomeAssistant.Off())
        );

        foreach (var (device, id) in (ValueTuple<TestDevice, string>[])[(intercom, intercom.DeviceId), (toilet, uniqueId)])
        {
            (await harness.RetainedAsync(HomeAssistant.SwitchTopic(device.DeviceId))).AssertIs(
                HomeAssistant.SwitchTopic(device.DeviceId),
                HomeAssistant.SwitchDiscovery(device, id)
            );
            (await harness.RetainedAsync(HomeAssistant.SensorTopic(device.DeviceId))).AssertIs(
                HomeAssistant.SensorTopic(device.DeviceId),
                HomeAssistant.SensorDiscovery(device, id)
            );
            (await harness.RetainedAsync(HomeAssistant.OccasionalSwitchTopic(device.DeviceId))).AssertIs(
                HomeAssistant.OccasionalSwitchTopic(device.DeviceId),
                HomeAssistant.OccasionalSwitchDiscovery(device, id)
            );
            (await harness.RetainedAsync(HomeAssistant.StateTopic(device.DeviceId))).AssertIs(
                HomeAssistant.StateTopic(device.DeviceId),
                HomeAssistant.Off()
            );
        }
    }

    [Fact]
    public async Task A_configuration_that_gains_or_loses_its_out_publishes_or_empties_the_switches_whatever_capabilities_it_lists_and_the_ambient_switch_plays_on_an_intercom()
    {
        await using var harness = await ServerHarness.StartAsync();
        var intercom = await harness.AddDeviceAsync("0x0a0001");
        var state = HomeAssistant.StateTopic(intercom.DeviceId);
        var observer = await harness.ObserveAsync("homeassistant/#", state);
        var noOut = intercom.ConfigurationWithCapabilities("intercom", "pa");
        noOut["audio_formats"]!.AsObject().Remove("out");

        (string Topic, JsonNode? Payload)[] found =
        [
            (HomeAssistant.SwitchTopic(intercom.DeviceId), HomeAssistant.SwitchDiscovery(intercom, intercom.DeviceId)),
            (HomeAssistant.SensorTopic(intercom.DeviceId), HomeAssistant.SensorDiscovery(intercom, intercom.DeviceId)),
            (HomeAssistant.OccasionalSwitchTopic(intercom.DeviceId), HomeAssistant.OccasionalSwitchDiscovery(intercom, intercom.DeviceId)),
            (state, HomeAssistant.Off()),
        ];
        (string Topic, JsonNode? Payload)[] emptied =
        [
            (HomeAssistant.SwitchTopic(intercom.DeviceId), null),
            (HomeAssistant.SensorTopic(intercom.DeviceId), null),
            (HomeAssistant.OccasionalSwitchTopic(intercom.DeviceId), null),
            (state, null),
        ];

        // An intercom's list, the same with no out, a value the server does not know, and an empty
        // list, each read before the next: a publication holds what holds as it goes.
        foreach (var (configuration, expected) in (ValueTuple<JsonObject, (string, JsonNode?)[]>[])
                 [
                     (intercom.ConfigurationWithCapabilities("intercom", "pa"), found),
                     (noOut, emptied),
                     (intercom.ConfigurationWithCapabilities("speaker"), found),
                     (intercom.ConfigurationWithCapabilities(), found),
                 ])
        {
            await intercom.PublishConfigurationAsync(configuration);
            foreach (var (topic, payload) in expected)
            {
                var message = await observer.NextAsync();
                if (payload == null)
                    message.AssertIs(topic, "");
                else
                    message.AssertIs(topic, payload);
            }
        }
        await intercom.PublishStateAsync();
        await harness.AwaitDeviceAsync(intercom.DeviceId, device => device.Online);

        // Switched on, the intercom plays in its own format: 20 ms at 16 kHz in one packet.
        await harness.UploadAsync("Rain", await Tracks.WhiteNoiseAsync("wav", TrackLength));
        await harness.SwitchAsync(intercom.DeviceId, "ON");
        (await observer.NextAsync()).AssertIs(state, HomeAssistant.On("Rain"));
        var packet = await intercom.NextPacketAsync();
        Assert.Equal(0, packet.Index);
        Assert.Equal(640, packet.Payload.Length);
    }

    [Fact]
    public async Task The_switch_starts_and_stops_the_ambient_sound_and_the_retained_state_says_so_with_the_track()
    {
        await using var harness = await ServerHarness.StartAsync();
        var toilet = await harness.AddToiletAsync("0x0b0001");
        var rain = await Tracks.WhiteNoiseAsync("wav", TrackLength);
        await harness.UploadAsync("Rain", rain);
        var state = HomeAssistant.StateTopic(toilet.DeviceId);
        var observer = await harness.ObserveAsync(state);
        (await observer.NextAsync()).AssertIs(state, HomeAssistant.Off());

        await harness.SwitchAsync(toilet.DeviceId, "ON");
        (await observer.NextAsync()).AssertIs(state, HomeAssistant.On("Rain"));
        (await harness.RetainedAsync(state)).AssertIs(state, HomeAssistant.On("Rain"));
        // Past the fade-in and the loop's seam.
        var packets = await toilet.NextPacketsAsync(AmbientAudio.Packets(TimeSpan.FromSeconds(1.2)));
        await harness.SwitchAsync(toilet.DeviceId, "OFF");
        packets.AddRange(await AmbientAudio.RestAsync(toilet));
        (await observer.NextAsync()).AssertIs(state, HomeAssistant.Off());
        (await harness.RetainedAsync(state)).AssertIs(state, HomeAssistant.Off());

        AmbientAudio.AssertNumbered(packets, first: 0);
        AmbientAudio.AssertOnePlayback(
            AmbientAudio.Samples(packets),
            await AmbientAudio.DecodedAsync(rain, DeviceApi.ToiletFormat),
            AmbientAudio.Fade,
            fadedOut: true
        );
    }

    [Theory]
    [InlineData("routes")]
    [InlineData("cap")]
    [InlineData("offline")]
    [InlineData("shutdown")]
    public async Task The_state_follows_the_playback_whether_the_routes_the_cap_the_device_going_offline_or_the_shutdown_ends_it(
        string end
    )
    {
        await using var harness = await ServerHarness.StartAsync(
            end == "cap" ? new Dictionary<string, string?> { ["AMBIENT_CAP_SECONDS"] = "1" } : null
        );
        const string deviceId = "0x0b0001";
        var state = HomeAssistant.StateTopic(deviceId);
        var observer = await harness.ObserveAsync(HomeAssistant.StatusTopic, state);
        (await observer.NextAsync()).AssertIs(HomeAssistant.StatusTopic, "online");
        var toilet = await harness.AddToiletAsync(deviceId);
        var rain = await Tracks.WhiteNoiseAsync("wav", TrackLength);
        await harness.UploadAsync("Rain", rain);
        (await observer.NextAsync()).AssertIs(state, HomeAssistant.Off());

        if (end == "routes")
            Assert.Equal("Rain", await harness.PlayAmbientAsync(toilet));
        else
            await harness.SwitchAsync(deviceId, "ON");
        (await observer.NextAsync()).AssertIs(state, HomeAssistant.On("Rain"));
        var packets = await toilet.NextPacketsAsync(AmbientAudio.Packets(TimeSpan.FromSeconds(0.6)));

        await (
            end switch
            {
                "routes" => harness.EndAmbientAsync(toilet),
                "offline" => toilet.PublishStateAsync(online: false),
                "shutdown" => harness.StopServerAsync(),
                _ => Task.CompletedTask,
            }
        );
        packets.AddRange(await AmbientAudio.RestAsync(toilet));
        (await observer.NextAsync()).AssertIs(state, HomeAssistant.Off());

        AmbientAudio.AssertOnePlayback(
            AmbientAudio.Samples(packets),
            await AmbientAudio.DecodedAsync(rain, DeviceApi.ToiletFormat),
            AmbientAudio.Fade,
            fadedOut: true
        );

        if (end == "shutdown")
            (await observer.NextAsync()).AssertIs(HomeAssistant.StatusTopic, "offline");

        // A device gone offline keeps its switches and sensor, which its state shows unavailable.
        if (end == "offline")
        {
            var uniqueId = DeviceApi.UniqueId(toilet);
            (await harness.RetainedAsync(HomeAssistant.SwitchTopic(deviceId))).AssertIs(
                HomeAssistant.SwitchTopic(deviceId),
                HomeAssistant.SwitchDiscovery(toilet, uniqueId)
            );
            (await harness.RetainedAsync(HomeAssistant.SensorTopic(deviceId))).AssertIs(
                HomeAssistant.SensorTopic(deviceId),
                HomeAssistant.SensorDiscovery(toilet, uniqueId)
            );
            (await harness.RetainedAsync(HomeAssistant.OccasionalSwitchTopic(deviceId))).AssertIs(
                HomeAssistant.OccasionalSwitchTopic(deviceId),
                HomeAssistant.OccasionalSwitchDiscovery(toilet, uniqueId)
            );
        }
    }

    [Theory]
    [InlineData("configuration")]
    [InlineData("state")]
    public async Task A_removed_device_has_its_switches_sensor_and_state_emptied_and_its_playback_s_end_publishes_nothing_after(
        string removal
    )
    {
        await using var harness = await ServerHarness.StartAsync();
        const string deviceId = "0x0b0001";
        var observer = await harness.ObserveAsync("homeassistant/#", HomeAssistant.StateTopic(deviceId));
        var toilet = await harness.AddToiletAsync(deviceId);
        await harness.UploadAsync("Rain", await Tracks.WhiteNoiseAsync("wav", TrackLength));
        var uniqueId = DeviceApi.UniqueId(toilet);

        await harness.SwitchAsync(deviceId, "ON");
        await toilet.NextPacketsAsync(AmbientAudio.Packets(TimeSpan.FromSeconds(0.6)));
        await (
            removal == "configuration"
                ? toilet.PublishConfigurationAsync(null)
                : toilet.PublishAsync("state", null, retain: true)
        );
        await AmbientAudio.RestAsync(toilet);

        // Back, the device is found again: whatever its playback's end published would come before.
        await toilet.PublishConfigurationAsync(DeviceApi.ToiletConfiguration(toilet));
        await toilet.PublishStateAsync();

        (string Topic, string Payload)[] found =
        [
            (HomeAssistant.SwitchTopic(deviceId), HomeAssistant.SwitchDiscovery(toilet, uniqueId).ToJsonString()),
            (HomeAssistant.SensorTopic(deviceId), HomeAssistant.SensorDiscovery(toilet, uniqueId).ToJsonString()),
            (HomeAssistant.OccasionalSwitchTopic(deviceId), HomeAssistant.OccasionalSwitchDiscovery(toilet, uniqueId).ToJsonString()),
            (HomeAssistant.StateTopic(deviceId), HomeAssistant.Off().ToJsonString()),
        ];
        (string Topic, string Payload)[] expected =
        [
            .. found,
            (HomeAssistant.StateTopic(deviceId), HomeAssistant.On("Rain").ToJsonString()),
            (HomeAssistant.SwitchTopic(deviceId), ""),
            (HomeAssistant.SensorTopic(deviceId), ""),
            (HomeAssistant.OccasionalSwitchTopic(deviceId), ""),
            (HomeAssistant.StateTopic(deviceId), ""),
            .. found,
        ];
        foreach (var (topic, payload) in expected)
        {
            var message = await observer.NextAsync();
            if (payload.Length == 0)
                message.AssertIs(topic, "");
            else
                message.AssertIs(topic, JsonNode.Parse(payload)!);
        }
    }

    [Fact]
    public async Task A_refused_start_leaves_the_switch_off()
    {
        await using var harness = await ServerHarness.StartAsync();
        const string deviceId = "0x0b0001";
        var state = HomeAssistant.StateTopic(deviceId);
        var observer = await harness.ObserveAsync(state);
        var toilet = await harness.AddToiletAsync(deviceId);
        (await observer.NextAsync()).AssertIs(state, HomeAssistant.Off());

        // No track to play.
        await harness.SwitchAsync(deviceId, "ON");
        (await observer.NextAsync()).AssertIs(state, HomeAssistant.Off());

        await harness.UploadAsync("Rain", await Tracks.WhiteNoiseAsync("wav", TrackLength));
        await harness.SwitchAsync(deviceId, "ON");
        (await observer.NextAsync()).AssertIs(state, HomeAssistant.On("Rain"));
        await toilet.NextPacketAsync();
    }

    [Fact]
    public async Task The_server_is_online_while_connected_offline_by_its_will_once_its_connection_is_lost_and_offline_at_a_clean_stop()
    {
        await using var harness = await ServerHarness.StartAsync();
        var observer = await harness.ObserveAsync(HomeAssistant.StatusTopic);
        var online = await observer.NextAsync();
        online.AssertIs(HomeAssistant.StatusTopic, "online");
        Assert.True(online.Retained);

        await harness.Broker.DropServerAsync();
        (await observer.NextAsync()).AssertIs(HomeAssistant.StatusTopic, "offline");
        (await harness.RetainedAsync(HomeAssistant.StatusTopic)).AssertIs(HomeAssistant.StatusTopic, "offline");
        // The server connects again on its own.
        (await observer.NextAsync()).AssertIs(HomeAssistant.StatusTopic, "online");

        await harness.StopServerAsync();
        (await observer.NextAsync()).AssertIs(HomeAssistant.StatusTopic, "offline");
        (await harness.RetainedAsync(HomeAssistant.StatusTopic)).AssertIs(HomeAssistant.StatusTopic, "offline");
    }

    [Fact]
    public async Task A_retained_command_is_ignored_so_a_stale_ON_starts_nothing_when_the_server_subscribes_again()
    {
        await using var harness = await ServerHarness.StartAsync();
        const string deviceId = "0x0b0001";
        await harness.UploadAsync("Rain", await Tracks.WhiteNoiseAsync("wav", TrackLength, seed: 1));
        await harness.UploadAsync("Snow", await Tracks.WhiteNoiseAsync("wav", TrackLength, seed: 2));
        await harness.SetStateAsync("Snow", TrackState.Disabled);
        // Retained while the server knows no such device, so the ON it hears now starts nothing.
        await harness.SwitchAsync(deviceId, "ON", retain: true);
        var toilet = await harness.AddToiletAsync(deviceId);
        var observer = await harness.ObserveAsync(HomeAssistant.SwitchTopic(deviceId));
        await observer.NextAsync();

        // On its new subscription the broker sends the server the retained ON, then the toilet's
        // configuration, whose discovery the server publishes again.
        await harness.Broker.DropServerAsync();
        (await observer.NextAsync()).AssertIs(
            HomeAssistant.SwitchTopic(deviceId),
            HomeAssistant.SwitchDiscovery(toilet, DeviceApi.UniqueId(toilet))
        );

        // A start the ON had begun would play Rain, the one Ambient track, and this one would join it.
        Assert.Equal("Snow", await harness.PlayAmbientAsync(toilet, "Snow"));
        Assert.Equal(0, (await toilet.NextPacketAsync()).Index);
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public async Task A_start_s_decode_holds_up_none_of_the_server_s_other_messages_the_doorbell_s_included()
    {
        using var ffmpeg = new HeldFfmpeg();
        await using var harness = await ServerHarness.StartAsync(
            services: services => services.AddSingleton(new AudioDecoder(ffmpeg.Executable))
        );
        // Firmware that publishes no capabilities and has no microphone gets no doorbell, so the
        // toilet's first packet is the released start's.
        var toilet = await harness.AddDeviceAsync("0x0b0001", DeviceApi.ToiletPrefix);
        var configuration = DeviceApi.ToiletConfiguration(toilet);
        configuration.Remove("capabilities");
        await toilet.PublishConfigurationAsync(configuration);
        await toilet.PublishStateAsync();
        await harness.AwaitDeviceAsync(toilet.DeviceId, device => device.Online);
        var intercom = await harness.AddDeviceAsync("0x0a0001");
        await intercom.ComeOnlineAsync();
        // Small enough for FFmpeg's input pipe to take whole while FFmpeg is held.
        await harness.UploadAsync("Rain", await Tracks.WhiteNoiseAsync("mp3", TrackLength));
        var state = HomeAssistant.StateTopic(toilet.DeviceId);
        var observer = await harness.ObserveAsync(state);
        (await observer.NextAsync()).AssertIs(state, HomeAssistant.Off());

        ffmpeg.Hold();
        await harness.SwitchAsync(toilet.DeviceId, "ON");
        await ffmpeg.HeldAsync();
        await harness.RingDoorbellAsync();
        await intercom.NextPacketAsync();

        ffmpeg.Release();
        (await observer.NextAsync()).AssertIs(state, HomeAssistant.On("Rain"));
        await toilet.NextPacketAsync();
    }

    // Asserts the messages on the topics of `device` among `messages` are `expected`, in this
    // order; a null payload is an emptied topic.
    private static void AssertMessages(
        List<ObservedMessage> messages,
        TestDevice device,
        params (string Topic, JsonNode? Payload)[] expected
    )
    {
        var received = messages.Where(message => message.Topic.Contains(device.DeviceId)).ToList();
        Assert.Equal(expected.Length, received.Count);
        foreach (var ((topic, payload), message) in expected.Zip(received))
        {
            if (payload == null)
                message.AssertIs(topic, "");
            else
                message.AssertIs(topic, payload);
        }
    }
}
