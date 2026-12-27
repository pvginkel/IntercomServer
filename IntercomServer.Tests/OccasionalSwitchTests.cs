using System.Text.Json.Nodes;
using IntercomServer.Tests.Harness;

namespace IntercomServer.Tests;

/// <summary>
/// The "Occasional sounds" switch, as Home Assistant meets it over the broker: a setting of each
/// device, on until it is set off, kept in <c>&lt;DATA_DIR&gt;/settings.json</c> beside the
/// loudness across a restart of the server and of the device, and published in the device's
/// state, which it shares with the ambient sound. A device switched off is never drawn as a
/// speaker, whether the wait or a trigger met the moment, and with every device off the moment
/// plays nothing; a sound already playing on it plays to its end. A command that is retained, is
/// neither <c>ON</c> nor <c>OFF</c>, or is for a device the server does not know is ignored and
/// logged, and so is what the settings file holds that is no such setting. The switch's
/// discovery is <c>AmbientSwitchTests</c>', beside the ambient switch's, and a trigger that names a
/// device switched off is <c>OccasionalTriggerTests</c>'.
/// </summary>
public sealed class OccasionalSwitchTests
{
    private const string SpeakerId = "0x0a0001";
    private const string OtherId = "0x0a0002";
    private const string ToiletId = "0x0b0001";

    private const string Skipped = "No speaker is idle, so this moment plays no occasional sound";

    private static readonly TimeSpan TrackLength = TimeSpan.FromSeconds(0.2);

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_switch_is_on_until_it_is_set_off_and_each_device_s_is_its_own()
    {
        await using var harness = await ServerHarness.StartAsync();
        var intercom = await harness.AddDeviceAsync(SpeakerId);
        await intercom.ComeOnlineAsync();
        await harness.AddToiletAsync(ToiletId);
        var state = HomeAssistant.StateTopic(SpeakerId);
        var observer = await harness.ObserveAsync(state);
        (await observer.NextAsync()).AssertIs(state, HomeAssistant.Off("ON"));

        foreach (var command in new[] { "OFF", "ON", "OFF" })
        {
            await harness.PublishAsync(HomeAssistant.OccasionalCommandTopic(SpeakerId), command);
            (await observer.NextAsync()).AssertIs(state, HomeAssistant.Off(command));
            (await harness.RetainedAsync(state)).AssertIs(state, HomeAssistant.Off(command));
        }

        var toiletState = HomeAssistant.StateTopic(ToiletId);
        (await harness.RetainedAsync(toiletState)).AssertIs(toiletState, HomeAssistant.Off("ON"));
    }

    [Fact]
    public async Task Neither_switch_moves_the_other_and_the_ambient_sound_plays_on_a_device_whose_occasional_sounds_are_off()
    {
        await using var harness = await ServerHarness.StartAsync();
        var toilet = await harness.AddToiletAsync(ToiletId);
        await harness.UploadAsync("Rain", await Tracks.WhiteNoiseAsync("wav", TimeSpan.FromSeconds(1)));
        var state = HomeAssistant.StateTopic(ToiletId);
        var observer = await harness.ObserveAsync(state);
        (await observer.NextAsync()).AssertIs(state, HomeAssistant.Off("ON"));

        await harness.SwitchAsync(ToiletId, "ON");
        (await observer.NextAsync()).AssertIs(state, HomeAssistant.On("Rain", "ON"));
        await harness.PublishAsync(HomeAssistant.OccasionalCommandTopic(ToiletId), "OFF");
        (await observer.NextAsync()).AssertIs(state, HomeAssistant.On("Rain", "OFF"));
        // Past the prebuffer, so the ambient sound plays on.
        await toilet.NextPacketsAsync(AmbientAudio.Packets(TimeSpan.FromSeconds(1.5)));
        await harness.SwitchAsync(ToiletId, "OFF");
        (await observer.NextAsync()).AssertIs(state, HomeAssistant.Off("OFF"));
        await AmbientAudio.RestAsync(toilet);

        await harness.SwitchAsync(ToiletId, "ON");
        (await observer.NextAsync()).AssertIs(state, HomeAssistant.On("Rain", "OFF"));
        await toilet.NextPacketAsync();
    }

    [Theory]
    [InlineData("wait")]
    [InlineData("trigger")]
    public async Task A_device_switched_off_is_never_drawn_while_another_is_on_and_is_drawn_once_switched_on_again(string met)
    {
        await using var harness = await ServerHarness.StartAsync(await SettingsAsync(met));
        var on = await harness.AddDeviceAsync(SpeakerId);
        await on.ComeOnlineAsync();
        // Three off beside the one on: a draw that did not read the switches would pick the one on
        // for all six sounds one time in four thousand.
        var off = new List<TestDevice> { await harness.AddToiletAsync(ToiletId) };
        foreach (var id in new[] { OtherId, "0x0a0003" })
        {
            off.Add(await harness.AddDeviceAsync(id));
            await off[^1].ComeOnlineAsync();
        }
        foreach (var device in off)
            await harness.SwitchOccasionalAsync(device.DeviceId, "OFF");
        var tracks = await harness.UploadNoiseAsync(LivePlayback.Format, TrackLength, "Chime");
        await harness.SetOccasionalAsync("Chime");

        var sounds = new List<AudioPacket>();
        for (var i = 0; i < 6; i++)
        {
            await MeetAsync(harness, met);
            var sound = await OccasionalSounds.NextSoundAsync(on);
            OccasionalSounds.AssertWhole(sound, tracks["Chime"]);
            sounds.AddRange(sound);
        }
        AmbientAudio.AssertNumbered(sounds, first: 0);
        Assert.All(off, device => Assert.Equal(0, device.ReceivedPacketCount));

        // Switched on again, one of them is the only one left to draw.
        await harness.SwitchOccasionalAsync(OtherId, "ON");
        await harness.SwitchOccasionalAsync(SpeakerId, "OFF");
        await MeetAsync(harness, met);
        OccasionalSounds.AssertWhole(await OccasionalSounds.NextSoundAsync(off[1]), tracks["Chime"]);
    }

    [Theory]
    [InlineData("wait")]
    [InlineData("trigger")]
    public async Task With_every_device_switched_off_a_moment_plays_nothing_and_is_logged_as_one_with_no_idle_speaker(string met)
    {
        using var log = ServerLog.Capture();
        await using var harness = await ServerHarness.StartAsync(await SettingsAsync(met));
        var intercom = await harness.AddDeviceAsync(SpeakerId);
        await intercom.ComeOnlineAsync();
        var toilet = await harness.AddToiletAsync(ToiletId);
        await harness.SwitchOccasionalAsync(SpeakerId, "OFF");
        await harness.SwitchOccasionalAsync(ToiletId, "OFF");
        var tracks = await harness.UploadNoiseAsync(LivePlayback.Format, TrackLength, "Chime");
        await harness.SetOccasionalAsync("Chime");

        await MeetAsync(harness, met);
        await log.LoggedAsync<OccasionalPlayer>(Skipped);
        Assert.Equal(0, intercom.ReceivedPacketCount);
        Assert.Equal(0, toilet.ReceivedPacketCount);
        Assert.DoesNotContain(log.Messages<OccasionalPlayer>(), message => message.StartsWith("Playing "));

        // The track kept its turn, and the first sound either is sent is the one after the switch.
        await harness.SwitchOccasionalAsync(SpeakerId, "ON");
        await MeetAsync(harness, met);
        var sound = await OccasionalSounds.NextSoundAsync(intercom);
        AmbientAudio.AssertNumbered(sound, first: 0);
        OccasionalSounds.AssertWhole(sound, tracks["Chime"]);
        Assert.Equal(0, toilet.ReceivedPacketCount);
    }

    [Fact]
    public async Task A_sound_playing_as_its_device_is_switched_off_plays_to_its_end_and_the_next_moment_does_not_draw_it()
    {
        using var log = ServerLog.Capture();
        await using var harness = await ServerHarness.StartAsync(await OccasionalSounds.TriggeredSettingsAsync());
        var intercom = await harness.AddDeviceAsync(SpeakerId);
        await intercom.ComeOnlineAsync();
        var tracks = await harness.UploadNoiseAsync(LivePlayback.Format, TimeSpan.FromSeconds(2), "Swell");
        await harness.SetOccasionalAsync("Swell");

        await harness.TriggerOccasionalAsync();
        var packets = await intercom.NextPacketsAsync(10);
        await harness.SwitchOccasionalAsync(SpeakerId, "OFF");
        // The switch is off while most of the sound is still to come.
        Assert.DoesNotContain(log.Messages<OccasionalPlayer>(), message => message.StartsWith("Ended "));
        packets.AddRange(await AmbientAudio.RestAsync(intercom));

        AmbientAudio.AssertNumbered(packets, first: 0);
        OccasionalSounds.AssertWhole(packets, tracks["Swell"]);
        await log.LoggedAsync<OccasionalPlayer>($"Ended occasional track Swell on device {SpeakerId}");
        await harness.TriggerOccasionalAsync();
        await log.LoggedAsync<OccasionalPlayer>(Skipped);
        Assert.Equal(0, intercom.ReceivedPacketCount);
    }

    [Fact]
    public async Task The_setting_is_kept_beside_the_loudness_across_the_device_announcing_itself_again_and_a_restart_of_the_server()
    {
        await using var first = await ServerHarness.StartAsync(await OccasionalSounds.TriggeredSettingsAsync());
        var state = HomeAssistant.StateTopic(SpeakerId);
        var intercom = await first.AddDeviceAsync(SpeakerId);
        await intercom.ComeOnlineAsync();
        await first.SwitchOccasionalAsync(SpeakerId, "OFF");
        // What was never set is not in the file.
        await AssertFileAsync(first.DataDirectory, """{"occasional_sounds":{"0x0a0001":false}}""");
        await first.SetOccasionalLoudnessAsync(-27.5);
        await AssertFileAsync(first.DataDirectory, """{"occasional_loudness":-27.5,"occasional_sounds":{"0x0a0001":false}}""");

        // The device starts again, and then is removed and comes back.
        var observer = await first.ObserveAsync(state);
        (await observer.NextAsync()).AssertIs(state, HomeAssistant.Off("OFF"));
        await intercom.ComeOnlineAsync();
        (await observer.NextAsync()).AssertIs(state, HomeAssistant.Off("OFF"));
        await intercom.PublishConfigurationAsync(null);
        (await observer.NextAsync()).AssertIs(state, "");
        await intercom.ComeOnlineAsync();
        (await observer.NextAsync()).AssertIs(state, HomeAssistant.Off("OFF"));

        // The server starts again on the same data volume, against a broker that retains nothing.
        await first.StopServerAsync();
        var settings = await OccasionalSounds.TriggeredSettingsAsync();
        settings["DATA_DIR"] = first.DataDirectory;
        await using var second = await ServerHarness.StartAsync(settings);
        var again = await second.AddDeviceAsync(SpeakerId);
        await again.ComeOnlineAsync();
        var other = await second.AddDeviceAsync(OtherId);
        await other.ComeOnlineAsync();
        await second.AwaitDeviceAsync(OtherId, device => device.Online);

        (await second.RetainedAsync(OccasionalSounds.StateTopic)).AssertIs(OccasionalSounds.StateTopic, OccasionalSounds.State(-27.5));
        await AssertStateAsync(second, SpeakerId, "OFF");
        await AssertStateAsync(second, OtherId, "ON");
        var tracks = await second.UploadNoiseAsync(LivePlayback.Format, TrackLength, "Chime");
        await second.SetOccasionalAsync("Chime");
        for (var i = 0; i < 6; i++)
        {
            await second.TriggerOccasionalAsync();
            OccasionalSounds.AssertWhole(await OccasionalSounds.NextSoundAsync(other), tracks["Chime"]);
        }
        Assert.Equal(0, again.ReceivedPacketCount);
    }

    [Fact]
    public async Task A_settings_file_that_holds_only_the_loudness_keeps_it_and_reads_every_device_as_on()
    {
        using var log = ServerLog.Capture();
        await WithSettingsFileAsync(
            """{"occasional_loudness":-27.5}""",
            async (harness, dataDirectory) =>
            {
                var intercom = await harness.AddDeviceAsync(SpeakerId);
                await intercom.ComeOnlineAsync();
                await harness.AddToiletAsync(ToiletId);

                (await harness.RetainedAsync(OccasionalSounds.StateTopic)).AssertIs(OccasionalSounds.StateTopic, OccasionalSounds.State(-27.5));
                await AssertStateAsync(harness, SpeakerId, "ON");
                await AssertStateAsync(harness, ToiletId, "ON");
                Assert.StartsWith("The occasional sound's loudness is -27.5 LUFS, as ", Assert.Single(log.Messages<ServerSettings>()));

                await harness.SwitchOccasionalAsync(ToiletId, "OFF");
                await AssertFileAsync(dataDirectory, """{"occasional_loudness":-27.5,"occasional_sounds":{"0x0b0001":false}}""");
            }
        );
    }

    [Theory]
    [InlineData("""{"occasional_loudness":-27.5,"occasional_sounds":["0x0a0001"]}""", -27.5, "ON")]
    [InlineData("""{"occasional_loudness":-27.5,"occasional_sounds":{"0x0a0001":"OFF","0x0a0002":false}}""", -27.5, "OFF")]
    [InlineData("""{"occasional_loudness":-5,"occasional_sounds":{"0x0a0002":false}}""", -20.0, "OFF")]
    public async Task What_the_settings_file_holds_that_is_no_setting_is_ignored_with_a_warning_and_the_rest_of_it_is_kept(
        string content,
        double loudness,
        string other
    )
    {
        using var log = ServerLog.Capture();
        await WithSettingsFileAsync(
            content,
            async (harness, _) =>
            {
                foreach (var id in new[] { SpeakerId, OtherId })
                    await (await harness.AddDeviceAsync(id)).ComeOnlineAsync();

                (await harness.RetainedAsync(OccasionalSounds.StateTopic)).AssertIs(OccasionalSounds.StateTopic, OccasionalSounds.State(loudness));
                await harness.AwaitDeviceAsync(OtherId, device => device.Online);
                await AssertStateAsync(harness, SpeakerId, "ON");
                await AssertStateAsync(harness, OtherId, other);
                Assert.StartsWith("Ignoring the occasional ", Assert.Single(log.Warnings()));
            }
        );
    }

    [Fact]
    public async Task A_retained_command_is_ignored_so_a_stale_one_does_not_set_the_switch_again_when_the_server_subscribes_again()
    {
        using var log = ServerLog.Capture();
        await using var harness = await ServerHarness.StartAsync();
        var intercom = await harness.AddDeviceAsync(SpeakerId);
        await intercom.ComeOnlineAsync();
        var state = HomeAssistant.StateTopic(SpeakerId);
        var observer = await harness.ObserveAsync(state);
        (await observer.NextAsync()).AssertIs(state, HomeAssistant.Off("ON"));
        // Retained: the server, subscribed, hears it as it is published, and sets it.
        await harness.PublishAsync(HomeAssistant.OccasionalCommandTopic(SpeakerId), "OFF", retain: true);
        (await observer.NextAsync()).AssertIs(state, HomeAssistant.Off("OFF"));
        await harness.PublishAsync(HomeAssistant.OccasionalCommandTopic(SpeakerId), "ON");
        (await observer.NextAsync()).AssertIs(state, HomeAssistant.Off("ON"));

        // On its new subscription the broker sends the server the retained command, then the
        // device's configuration, whose state the server publishes again.
        await harness.Broker.DropServerAsync();
        await log.LoggedAsync<DeviceSwitches>($"Ignoring the retained occasional sounds command OFF for device {SpeakerId}");
        (await observer.NextAsync()).AssertIs(state, HomeAssistant.Off("ON"));
    }

    [Fact]
    public async Task A_command_that_is_neither_ON_nor_OFF_or_is_for_a_device_the_server_does_not_know_sets_nothing_and_is_logged()
    {
        using var log = ServerLog.Capture();
        await using var harness = await ServerHarness.StartAsync();
        var intercom = await harness.AddDeviceAsync(SpeakerId);
        await intercom.ComeOnlineAsync();
        await harness.AwaitDeviceAsync(SpeakerId, device => device.Online);

        await harness.PublishAsync(HomeAssistant.OccasionalCommandTopic(SpeakerId), "off");
        await log.LoggedAsync<DeviceSwitches>($"Ignoring the unknown occasional sounds command off for device {SpeakerId}");
        await harness.PublishAsync(HomeAssistant.OccasionalCommandTopic(OtherId), "OFF");
        await log.LoggedAsync<DeviceSwitches>(
            $"Ignoring the occasional sounds command OFF for device {OtherId}, which the server does not know"
        );

        Assert.False(File.Exists(SettingsFile(harness.DataDirectory)));
        await AssertStateAsync(harness, SpeakerId, "ON");
    }

    // The settings of a player whose moments the wait meets, a second apart, or only a trigger.
    private static Task<Dictionary<string, string?>> SettingsAsync(string met) =>
        met == "wait" ? OccasionalSounds.SettingsAsync() : OccasionalSounds.TriggeredSettingsAsync();

    // A moment the trigger meets now; the wait meets its own.
    private static Task MeetAsync(ServerHarness harness, string met) =>
        met == "wait" ? Task.CompletedTask : harness.TriggerOccasionalAsync();

    private static async Task AssertStateAsync(ServerHarness harness, string deviceId, string occasionalSounds)
    {
        var state = HomeAssistant.StateTopic(deviceId);
        await using var observer = await MqttObserver.SubscribeAsync(harness.Broker, state);
        (await observer.NextAsync()).AssertIs(state, HomeAssistant.Off(occasionalSounds));
    }

    private static async Task WithSettingsFileAsync(string content, Func<ServerHarness, string, Task> test)
    {
        var dataDirectory = Directory.CreateTempSubdirectory("intercom-server-tests-").FullName;
        try
        {
            await File.WriteAllTextAsync(SettingsFile(dataDirectory), content, Cancellation);
            var settings = await OccasionalSounds.TriggeredSettingsAsync();
            settings["DATA_DIR"] = dataDirectory;
            await using var harness = await ServerHarness.StartAsync(settings);
            await test(harness, dataDirectory);
        }
        finally
        {
            Directory.Delete(dataDirectory, recursive: true);
        }
    }

    private static async Task AssertFileAsync(string dataDirectory, string expected)
    {
        var content = await File.ReadAllTextAsync(SettingsFile(dataDirectory), Cancellation);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), JsonNode.Parse(content)), $"Expected {expected}, got {content}.");
    }

    private static string SettingsFile(string dataDirectory) => Path.Combine(dataDirectory, "settings.json");
}
