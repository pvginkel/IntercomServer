using IntercomServer.Tests.Harness;

namespace IntercomServer.Tests;

/// <summary>
/// The players after another scheme is set active: what plays finishes as it would have, and the
/// next track comes from the new scheme. The ambient sound's next start, by the device route or
/// Home Assistant's switch, picks an Ambient track of the new scheme, a start that names a track
/// names one of it, and the occasional sound's next moment plays an Occasional track of it, in a
/// round of its own, so a name played in the old scheme is not skipped in the new one.
/// </summary>
public sealed class SchemeSwitchTests
{
    private const string Default = TrackStore.DefaultScheme;

    private static readonly TimeSpan TrackLength = TimeSpan.FromSeconds(1);

    [Fact]
    public async Task An_ambient_playback_under_way_plays_on_and_the_next_start_picks_from_the_new_scheme()
    {
        await using var harness = await ServerHarness.StartAsync();
        var toilet = await harness.AddToiletAsync("0x0b0001");
        var rain = await Tracks.WhiteNoiseAsync("wav", TrackLength, seed: 1);
        await harness.UploadAsync("Rain", rain);
        await harness.UploadAsync("Snow", await Tracks.WhiteNoiseAsync("wav", TrackLength, seed: 2));
        await harness.MakeSchemeAsync("Christmas");
        await harness.UploadAsync("Bells", await Tracks.WhiteNoiseAsync("wav", TrackLength, seed: 3), "Christmas");

        Assert.Equal("Rain", await harness.PlayAmbientAsync(toilet, "Rain"));
        var packets = await toilet.NextPacketsAsync(AmbientAudio.Packets(TimeSpan.FromSeconds(0.6)));
        await harness.SetActiveAsync("Christmas");
        // On past the loop's seam, where a playback that picked again would play another track.
        packets.AddRange(await toilet.NextPacketsAsync(AmbientAudio.Packets(TimeSpan.FromSeconds(0.6))));
        Assert.Equal("Rain", (await harness.AwaitDeviceAsync(toilet.DeviceId, _ => true)).Track);
        await harness.EndAmbientAsync(toilet);
        packets.AddRange(await AmbientAudio.RestAsync(toilet));

        AmbientAudio.AssertOnePlayback(
            AmbientAudio.Samples(packets),
            await AmbientAudio.DecodedAsync(rain, DeviceApi.ToiletFormat),
            AmbientAudio.Fade,
            fadedOut: true
        );
        for (var start = 0; start < 3; start++)
        {
            Assert.Equal("Bells", await harness.PlayAmbientAsync(toilet));
            await harness.EndAmbientAsync(toilet);
        }
    }

    [Fact]
    public async Task Home_Assistant_s_switch_starts_a_track_of_the_new_scheme()
    {
        await using var harness = await ServerHarness.StartAsync();
        var toilet = await harness.AddToiletAsync("0x0b0001");
        await harness.UploadAsync("Rain", await Tracks.WhiteNoiseAsync("wav", TrackLength, seed: 1));
        await harness.MakeSchemeAsync("Christmas");
        await harness.UploadAsync("Bells", await Tracks.WhiteNoiseAsync("wav", TrackLength, seed: 3), "Christmas");
        var state = HomeAssistant.StateTopic(toilet.DeviceId);
        var observer = await harness.ObserveAsync(state);
        (await observer.NextAsync()).AssertIs(state, HomeAssistant.Off());

        await harness.SetActiveAsync("Christmas");
        await harness.SwitchAsync(toilet.DeviceId, "ON");

        (await observer.NextAsync()).AssertIs(state, HomeAssistant.On("Bells"));
        await harness.SwitchAsync(toilet.DeviceId, "OFF");
        (await observer.NextAsync()).AssertIs(state, HomeAssistant.Off());
    }

    [Fact]
    public async Task A_start_that_names_a_track_names_one_of_the_active_scheme()
    {
        await using var harness = await ServerHarness.StartAsync();
        var toilet = await harness.AddToiletAsync("0x0b0001");
        await harness.UploadAsync("Rain", await Tracks.WhiteNoiseAsync("wav", TrackLength, seed: 1));
        await harness.UploadAsync("Owl", await Tracks.WhiteNoiseAsync("wav", TrackLength, seed: 2));
        await harness.MakeSchemeAsync("Christmas");
        var christmasRain = await Tracks.WhiteNoiseAsync("wav", TrackLength, seed: 3);
        await harness.UploadAsync("Rain", christmasRain, "Christmas");
        await harness.SetStateAsync("Rain", TrackState.Disabled, "Christmas");

        await harness.SetActiveAsync("Christmas");
        using (var owl = await harness.StartAmbientAsync(harness.UserToken(), toilet.DeviceId, "Owl"))
            Assert.Equal("There is no track named 'Owl'.", await TrackApi.ReadProblemDetailAsync(owl));
        Assert.Equal("Rain", await harness.PlayAmbientAsync(toilet, "rain"));
        var packets = await toilet.NextPacketsAsync(AmbientAudio.Packets(TimeSpan.FromSeconds(0.7)));
        await harness.EndAmbientAsync(toilet);
        packets.AddRange(await AmbientAudio.RestAsync(toilet));

        AmbientAudio.AssertOnePlayback(
            AmbientAudio.Samples(packets),
            await AmbientAudio.DecodedAsync(christmasRain, DeviceApi.ToiletFormat),
            AmbientAudio.Fade,
            fadedOut: true
        );
    }

    [Fact]
    public async Task An_occasional_sound_playing_at_a_switch_plays_to_its_end()
    {
        await using var harness = await ServerHarness.StartAsync(await OccasionalSounds.TriggeredSettingsAsync());
        var intercom = await harness.AddDeviceAsync("0x0a0001");
        await intercom.ComeOnlineAsync();
        var swell = await Tracks.WhiteNoiseAsync("wav", TrackLength, seed: 1);
        await harness.UploadAsync("Swell", swell);
        await harness.SetOccasionalAsync("Swell");
        await harness.MakeSchemeAsync("Christmas");

        await harness.TriggerOccasionalAsync();
        var sound = new List<AudioPacket> { await intercom.NextPacketAsync() };
        await harness.SetActiveAsync("Christmas");
        sound.AddRange(await AmbientAudio.RestAsync(intercom));

        OccasionalSounds.AssertWhole(sound, await AmbientAudio.DecodedAsync(swell, LivePlayback.Format));
    }

    [Fact]
    public async Task The_next_occasional_moment_plays_a_track_of_the_new_scheme_in_a_round_of_its_own()
    {
        await using var harness = await ServerHarness.StartAsync(await OccasionalSounds.TriggeredSettingsAsync());
        var intercom = await harness.AddDeviceAsync("0x0a0001");
        await intercom.ComeOnlineAsync();
        await harness.MakeSchemeAsync("Christmas");
        var tracks = new Dictionary<string, short[]>();
        foreach (var (scheme, name, seed) in new[] { (Default, "A", 1), ("Christmas", "A", 2), ("Christmas", "C", 3) })
        {
            var noise = await Tracks.WhiteNoiseAsync("wav", TimeSpan.FromSeconds(0.1), seed);
            await harness.UploadAsync(name, noise, scheme);
            await harness.SetStateAsync(name, TrackState.Occasional, scheme);
            tracks[$"{scheme} {name}"] = await AmbientAudio.DecodedAsync(noise, LivePlayback.Format);
        }

        // Default's A plays, then Christmas's first, until that is Christmas's A: a round that
        // went on from Default's would skip the name A, and never start with it.
        var firsts = new List<string>();
        do
        {
            Assert.True(firsts.Count < 16, $"Christmas's first was {string.Join(", ", firsts)}.");
            await harness.SetActiveAsync(Default);
            await harness.TriggerOccasionalAsync();
            Assert.Equal("Default A", OccasionalSounds.Which(await OccasionalSounds.NextSoundAsync(intercom), tracks));

            await harness.SetActiveAsync("Christmas");
            await harness.TriggerOccasionalAsync();
            firsts.Add(OccasionalSounds.Which(await OccasionalSounds.NextSoundAsync(intercom), tracks));
            Assert.StartsWith("Christmas ", firsts[^1]);
        } while (firsts[^1] != "Christmas A");
    }
}
