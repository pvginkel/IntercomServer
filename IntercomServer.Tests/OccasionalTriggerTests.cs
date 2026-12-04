using System.Runtime.Versioning;
using IntercomServer.Tests.Harness;
using Microsoft.Extensions.DependencyInjection;

namespace IntercomServer.Tests;

/// <summary>
/// A trigger, as IntercomTestWeb's buttons publish it, meets a moment now: it cuts the wait short,
/// whatever the window, and plays the round's next track on a speaker drawn among the idle ones,
/// or on the device it names, excluded or not, so long as that device is a speaker and idle; when
/// it is not, nothing plays, the server logs why and the track keeps its turn. One that comes
/// while a moment is under way plays nothing and is not kept for later, and one with no
/// Occasional track is logged. Each is logged as it comes. A retained trigger, or one whose
/// payload is not <c>true</c>, is ignored. The moment runs off the MQTT handler, so a held decode
/// holds up nothing else. The wait after it is <c>PacingTests</c>'.
/// </summary>
public sealed class OccasionalTriggerTests
{
    private const string Busy = "A moment of the occasional sound is under way, so the trigger plays nothing";

    private const string SpeakerId = "0x0a0001";
    private const string OtherId = "0x0a0002";

    private static readonly TimeSpan TrackLength = TimeSpan.FromSeconds(0.3);

    [Theory]
    [InlineData(nameof(OccasionalWindow.Holding))]
    [InlineData(nameof(OccasionalWindow.Later))]
    [InlineData(nameof(OccasionalWindow.Ended))]
    public async Task A_trigger_cuts_the_wait_short_and_plays_the_round_s_next_track_now_inside_the_window_or_outside_it(string window)
    {
        using var log = ServerLog.Capture();
        await using var harness = await ServerHarness.StartAsync(
            await OccasionalSounds.TriggeredSettingsAsync(Enum.Parse<OccasionalWindow>(window))
        );
        var intercom = await harness.AddDeviceAsync(SpeakerId);
        await intercom.ComeOnlineAsync();
        var tracks = await harness.UploadNoiseAsync(LivePlayback.Format, TrackLength, "Chime");
        await harness.SetOccasionalAsync("Chime");

        await harness.TriggerOccasionalAsync();
        var first = await OccasionalSounds.NextSoundAsync(intercom);
        // The wait after it is cut short too.
        await harness.TriggerOccasionalAsync();
        var second = await OccasionalSounds.NextSoundAsync(intercom);

        AmbientAudio.AssertNumbered([.. first, .. second], first: 0);
        OccasionalSounds.AssertWhole(first, tracks["Chime"]);
        OccasionalSounds.AssertWhole(second, tracks["Chime"]);
        var messages = log.Messages<OccasionalPlayer>();
        Assert.Equal(6, messages.Count);
        for (var i = 0; i < messages.Count; i += 3)
        {
            Assert.Equal("Received a trigger of the occasional sound", messages[i]);
            Assert.StartsWith($"Playing occasional track Chime on device {SpeakerId} at a gain of ", messages[i + 1]);
            Assert.Equal($"Ended occasional track Chime on device {SpeakerId}", messages[i + 2]);
        }
    }

    [Fact]
    public async Task A_trigger_on_a_device_plays_on_it_though_OCCASIONAL_EXCLUDED_DEVICES_names_it_and_one_on_no_device_never_draws_it()
    {
        using var log = ServerLog.Capture();
        var settings = await OccasionalSounds.TriggeredSettingsAsync();
        settings["OCCASIONAL_EXCLUDED_DEVICES"] = SpeakerId;
        await using var harness = await ServerHarness.StartAsync(settings);
        var excluded = await harness.AddDeviceAsync(SpeakerId);
        var other = await harness.AddDeviceAsync(OtherId);
        await excluded.ComeOnlineAsync();
        await other.ComeOnlineAsync();
        var tracks = await harness.UploadNoiseAsync(LivePlayback.Format, TrackLength, "Chime");
        await harness.SetOccasionalAsync("Chime");

        await harness.TriggerOccasionalAsync(SpeakerId);
        var named = await OccasionalSounds.NextSoundAsync(excluded);
        await harness.TriggerOccasionalAsync();
        var drawn = await OccasionalSounds.NextSoundAsync(other);

        AmbientAudio.AssertNumbered(named, first: 0);
        OccasionalSounds.AssertWhole(named, tracks["Chime"]);
        // The first sound it was sent: the named one played on the excluded device alone.
        AmbientAudio.AssertNumbered(drawn, first: 0);
        OccasionalSounds.AssertWhole(drawn, tracks["Chime"]);
        Assert.Equal(0, excluded.ReceivedPacketCount);
        Assert.Contains($"Received a trigger of the occasional sound on device {SpeakerId}", log.Messages<OccasionalPlayer>());
    }

    [Theory]
    [InlineData("unknown", "is not known to the server")]
    [InlineData("offline", "is offline")]
    [InlineData("endpoint", "advertises no audio endpoint the server can parse")]
    [InlineData("format", "advertises no audio_formats.out the server can send")]
    [InlineData("busy", "is busy")]
    public async Task A_trigger_on_a_device_that_is_no_speaker_or_is_busy_plays_nothing_logs_why_and_the_track_keeps_its_turn(
        string target,
        string why
    )
    {
        using var log = ServerLog.Capture();
        await using var harness = await ServerHarness.StartAsync(await OccasionalSounds.TriggeredSettingsAsync());
        var speaker = await harness.AddDeviceAsync(SpeakerId);
        await speaker.ComeOnlineAsync();
        var tracks = await harness.UploadNoiseAsync(LivePlayback.Format, TrackLength, "A", "B");
        var targetId = target == "busy" ? "0x0b0001" : OtherId;
        switch (target)
        {
            case "offline":
                var offline = await harness.AddDeviceAsync(targetId);
                await offline.PublishConfigurationAsync();
                await offline.PublishStateAsync(online: false);
                break;

            case "endpoint":
                var noEndpoint = await harness.AddDeviceAsync(targetId);
                var withoutEndpoint = noEndpoint.DefaultConfiguration();
                withoutEndpoint.Remove("endpoint");
                await noEndpoint.PublishConfigurationAsync(withoutEndpoint);
                await noEndpoint.PublishStateAsync();
                break;

            case "format":
                var stereo = await harness.AddDeviceAsync(targetId);
                var stereoOut = stereo.DefaultConfiguration();
                stereoOut["audio_formats"]!["out"]!["channel_layout"] = "stereo";
                await stereo.PublishConfigurationAsync(stereoOut);
                await stereo.PublishStateAsync();
                break;

            case "busy":
                var toilet = await harness.AddToiletAsync(targetId);
                await harness.UploadAsync("Rain", await Tracks.WhiteNoiseAsync("wav", TimeSpan.FromSeconds(1), seed: 3));
                await harness.PlayAmbientAsync(toilet, "Rain");
                break;
        }

        foreach (var name in tracks.Keys)
            await harness.SetOccasionalAsync(name);
        await harness.TriggerOccasionalAsync();
        var first = OccasionalSounds.Which(await OccasionalSounds.NextSoundAsync(speaker), tracks);
        await harness.TriggerOccasionalAsync(targetId);
        await log.LoggedAsync<OccasionalPlayer>($"Device {targetId} {why}, so the trigger plays no occasional sound on it");
        await harness.TriggerOccasionalAsync();
        var second = OccasionalSounds.Which(await OccasionalSounds.NextSoundAsync(speaker), tracks);

        // The round's other track: had the refused trigger taken its turn, the round would have
        // ended, and the next one's first is never the last one played.
        Assert.NotEqual(first, second);
        Assert.Contains($"Received a trigger of the occasional sound on device {targetId}", log.Messages<OccasionalPlayer>());
    }

    [Fact]
    public async Task A_trigger_while_a_sound_plays_plays_nothing_is_logged_and_is_not_kept_for_later()
    {
        using var log = ServerLog.Capture();
        await using var harness = await ServerHarness.StartAsync(await OccasionalSounds.TriggeredSettingsAsync());
        var intercom = await harness.AddDeviceAsync(SpeakerId);
        var other = await harness.AddDeviceAsync(OtherId);
        await intercom.ComeOnlineAsync();
        await other.ComeOnlineAsync();
        var tracks = await harness.UploadNoiseAsync(LivePlayback.Format, TimeSpan.FromSeconds(2), "Swell");
        await harness.SetOccasionalAsync("Swell");

        await harness.TriggerOccasionalAsync(SpeakerId);
        var packets = await intercom.NextPacketsAsync(20);
        await harness.TriggerOccasionalAsync();
        await harness.TriggerOccasionalAsync(OtherId);
        packets.AddRange(await AmbientAudio.RestAsync(intercom));

        // One whole sound, and none after it: one kept for later would have followed it.
        AmbientAudio.AssertNumbered(packets, first: 0);
        OccasionalSounds.AssertWhole(packets, tracks["Swell"]);
        Assert.Equal(2, log.Messages<OccasionalPlayer>().Count(message => message == Busy));
        // Once it has ended, a trigger plays, the first sound the other device is sent.
        await harness.TriggerOccasionalAsync(OtherId);
        var later = await OccasionalSounds.NextSoundAsync(other);
        AmbientAudio.AssertNumbered(later, first: 0);
        OccasionalSounds.AssertWhole(later, tracks["Swell"]);
        Assert.Equal(0, intercom.ReceivedPacketCount);
    }

    [Fact]
    public async Task A_trigger_with_no_Occasional_track_plays_nothing_and_is_logged()
    {
        using var log = ServerLog.Capture();
        await using var harness = await ServerHarness.StartAsync(await OccasionalSounds.TriggeredSettingsAsync());
        var intercom = await harness.AddDeviceAsync(SpeakerId);
        await intercom.ComeOnlineAsync();
        var tracks = await harness.UploadNoiseAsync(LivePlayback.Format, TrackLength, "Chime");

        await harness.TriggerOccasionalAsync();
        await log.LoggedAsync<OccasionalPlayer>("No track is set to Occasional, so the trigger plays no occasional sound");
        await harness.SetOccasionalAsync("Chime");
        await harness.TriggerOccasionalAsync();
        var sound = await OccasionalSounds.NextSoundAsync(intercom);

        AmbientAudio.AssertNumbered(sound, first: 0);
        OccasionalSounds.AssertWhole(sound, tracks["Chime"]);
    }

    [Fact]
    public async Task A_retained_trigger_or_one_whose_payload_is_not_true_is_ignored()
    {
        using var log = ServerLog.Capture();
        await using var harness = await ServerHarness.StartAsync(await OccasionalSounds.TriggeredSettingsAsync());
        var intercom = await harness.AddDeviceAsync(SpeakerId);
        await intercom.ComeOnlineAsync();
        var tracks = await harness.UploadNoiseAsync(LivePlayback.Format, TrackLength, "Chime");
        var topic = OccasionalSounds.TriggerTopic(SpeakerId);
        // Retained while no track is Occasional, so the trigger the server hears now plays nothing.
        await harness.PublishAsync(topic, "true", retain: true);
        await log.LoggedAsync<OccasionalPlayer>("No track is set to Occasional, so the trigger plays no occasional sound");
        await harness.SetOccasionalAsync("Chime");

        // On its new subscription the broker sends the server the retained trigger.
        await harness.Broker.DropServerAsync();
        await log.LoggedAsync<Server>($"Ignoring the retained trigger true on {topic}");
        await harness.PublishAsync(OccasionalSounds.TriggerTopic(), "yes");
        await log.LoggedAsync<Server>($"Ignoring the trigger yes on {OccasionalSounds.TriggerTopic()}, which is not true");
        await harness.TriggerOccasionalAsync();
        var sound = await OccasionalSounds.NextSoundAsync(intercom);

        AmbientAudio.AssertNumbered(sound, first: 0);
        OccasionalSounds.AssertWhole(sound, tracks["Chime"]);
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public async Task A_trigger_s_decode_holds_up_none_of_the_server_s_other_messages_the_doorbell_s_included()
    {
        using var ffmpeg = new HeldFfmpeg();
        await using var harness = await ServerHarness.StartAsync(
            await OccasionalSounds.TriggeredSettingsAsync(),
            services => services.AddSingleton(new AudioDecoder(ffmpeg.Executable))
        );
        var intercom = await harness.AddDeviceAsync(SpeakerId);
        await intercom.ComeOnlineAsync();
        await harness.UploadAsync("Chime", await Tracks.WhiteNoiseAsync("wav", TrackLength));
        await harness.SetOccasionalAsync("Chime");

        ffmpeg.Hold();
        await harness.TriggerOccasionalAsync(SpeakerId);
        await ffmpeg.HeldAsync();
        await harness.RingDoorbellAsync();

        // The doorbell plays while the trigger's decode is held.
        Assert.Equal(0, (await intercom.NextPacketAsync()).Index);
        ffmpeg.Release();
    }
}
