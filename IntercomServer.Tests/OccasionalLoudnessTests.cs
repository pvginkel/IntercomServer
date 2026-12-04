using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json.Nodes;
using IntercomServer.Tests.Harness;

namespace IntercomServer.Tests;

/// <summary>
/// The occasional sound's loudness, a setting the server keeps at run time: −20 LUFS until it is
/// set on <c>intercom/server/set/occasional_loudness</c>, as IntercomTestWeb's slider sets it, to
/// a loudness from −60 to −10 LUFS, whole or fractional; kept in <c>&lt;DATA_DIR&gt;/settings.json</c>
/// across a restart; and published, retained, on <c>intercom/server/state</c> at each connect and
/// each change. A set that is retained, or not such a loudness, is ignored and logged, and so is
/// a settings file that does not hold one. A sound takes the loudness its start finds, and plays
/// at the whole gain to it, its peaks limited to −1 dBFS.
/// </summary>
public sealed class OccasionalLoudnessTests
{
    private const string SpeakerId = "0x0a0001";

    private const string StateTopic = OccasionalSounds.StateTopic;

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_loudness_is_minus_20_LUFS_until_set_and_one_set_is_published_retained_and_kept_across_a_restart()
    {
        await using var first = await ServerHarness.StartAsync(await OccasionalSounds.TriggeredSettingsAsync());
        var initial = await first.RetainedAsync(StateTopic);
        initial.AssertIs(StateTopic, OccasionalSounds.State(-20));
        Assert.False(File.Exists(SettingsFile(first.DataDirectory)));

        await first.SetOccasionalLoudnessAsync(-27.5);
        (await first.RetainedAsync(StateTopic)).AssertIs(StateTopic, OccasionalSounds.State(-27.5));
        Assert.True(
            JsonNode.DeepEquals(
                OccasionalSounds.State(-27.5),
                JsonNode.Parse(await File.ReadAllTextAsync(SettingsFile(first.DataDirectory), Cancellation))
            )
        );

        // The server starts again on the same data volume, against a broker that retains nothing.
        await first.StopServerAsync();
        var settings = await OccasionalSounds.TriggeredSettingsAsync();
        settings["DATA_DIR"] = first.DataDirectory;
        await using var second = await ServerHarness.StartAsync(settings);

        (await second.RetainedAsync(StateTopic)).AssertIs(StateTopic, OccasionalSounds.State(-27.5));
        var intercom = await second.AddDeviceAsync(SpeakerId);
        await intercom.ComeOnlineAsync();
        var chime = await Tracks.WhiteNoiseAsync("wav", TimeSpan.FromSeconds(0.5));
        await second.UploadAsync("Chime", chime);
        await second.SetOccasionalAsync("Chime");
        var measured = await AmbientAudio.MeasuredAsync(chime, LivePlayback.Format);
        await second.TriggerOccasionalAsync();
        var sound = await OccasionalSounds.NextSoundAsync(intercom);
        var gain = AmbientAudio.AssertOnePlayback(
            AmbientAudio.Samples(sound),
            await AmbientAudio.DecodedAsync(chime, LivePlayback.Format),
            fade: 0,
            fadedOut: false
        );
        Assert.InRange(gain, -27.5 - measured.Loudness - 0.01, -27.5 - measured.Loudness + 0.01);
    }

    [Fact]
    public async Task A_set_takes_effect_from_the_next_sound_and_a_sound_playing_keeps_its_level()
    {
        await using var harness = await ServerHarness.StartAsync(await OccasionalSounds.TriggeredSettingsAsync());
        var intercom = await harness.AddDeviceAsync(SpeakerId);
        await intercom.ComeOnlineAsync();
        var swell = await Tracks.WhiteNoiseAsync("wav", TimeSpan.FromSeconds(2));
        await harness.UploadAsync("Swell", swell);
        await harness.SetOccasionalAsync("Swell");
        var track = await AmbientAudio.DecodedAsync(swell, LivePlayback.Format);
        var measured = await AmbientAudio.MeasuredAsync(swell, LivePlayback.Format);

        await harness.TriggerOccasionalAsync();
        var playing = await intercom.NextPacketsAsync(10);
        await harness.SetOccasionalLoudnessAsync(-30);
        playing.AddRange(await AmbientAudio.RestAsync(intercom));
        await harness.TriggerOccasionalAsync();
        var next = await OccasionalSounds.NextSoundAsync(intercom);

        // Each whole, at one gain from its start to its end.
        AssertWholeAt(playing, -20);
        AssertWholeAt(next, -30);

        void AssertWholeAt(List<AudioPacket> sound, double loudness)
        {
            var samples = AmbientAudio.Samples(sound);
            Assert.Equal(track.Length, samples.Length);
            var gain = AmbientAudio.AssertOnePlayback(samples, track, fade: 0, fadedOut: false);
            Assert.InRange(gain, loudness - measured.Loudness - 0.01, loudness - measured.Loudness + 0.01);
        }
    }

    [Theory]
    [InlineData("-60", -60.0)]
    [InlineData("-10", -10.0)]
    [InlineData("-23.5", -23.5)]
    [InlineData("-1.5e1", -15.0)]
    public async Task A_loudness_from_minus_60_to_minus_10_LUFS_whole_or_fractional_is_taken_and_logged(string payload, double loudness)
    {
        using var log = ServerLog.Capture();
        await using var harness = await ServerHarness.StartAsync(await OccasionalSounds.TriggeredSettingsAsync());
        var observer = await harness.ObserveAsync(StateTopic);
        (await observer.NextAsync()).AssertIs(StateTopic, OccasionalSounds.State(-20));

        await harness.PublishAsync(OccasionalSounds.LoudnessTopic, payload);

        var published = await observer.NextAsync();
        published.AssertIs(StateTopic, OccasionalSounds.State(loudness));
        Assert.False(published.Retained);
        Assert.Contains(
            string.Create(CultureInfo.InvariantCulture, $"The occasional sound's loudness is {loudness} LUFS from its next sound"),
            log.Messages<Server>()
        );
    }

    [Theory]
    [InlineData("-60.5")]
    [InlineData("-9.9")]
    [InlineData("0")]
    [InlineData("loud")]
    [InlineData("-20 LUFS")]
    [InlineData("NaN")]
    [InlineData("-Infinity")]
    public async Task A_set_that_is_not_a_loudness_from_minus_60_to_minus_10_LUFS_is_ignored_with_a_warning(string payload)
    {
        using var log = ServerLog.Capture();
        await using var harness = await ServerHarness.StartAsync(await OccasionalSounds.TriggeredSettingsAsync());
        var observer = await harness.ObserveAsync(StateTopic);
        (await observer.NextAsync()).AssertIs(StateTopic, OccasionalSounds.State(-20));

        await harness.PublishAsync(OccasionalSounds.LoudnessTopic, payload);
        await log.LoggedAsync<Server>(
            $"Ignoring the occasional loudness {payload} on {OccasionalSounds.LoudnessTopic}, which is not a loudness from -60 to -10 LUFS"
        );
        await harness.PublishAsync(OccasionalSounds.LoudnessTopic, "-25");

        // Nothing went out for the one ignored: the next state is the next set's.
        (await observer.NextAsync()).AssertIs(StateTopic, OccasionalSounds.State(-25));
    }

    [Fact]
    public async Task A_retained_set_is_ignored_so_a_stale_one_does_not_set_the_loudness_again_when_the_server_subscribes_again()
    {
        using var log = ServerLog.Capture();
        await using var harness = await ServerHarness.StartAsync(await OccasionalSounds.TriggeredSettingsAsync());
        var observer = await harness.ObserveAsync(StateTopic);
        (await observer.NextAsync()).AssertIs(StateTopic, OccasionalSounds.State(-20));
        // Retained: the server, subscribed, hears it as it is published, and sets it.
        await harness.PublishAsync(OccasionalSounds.LoudnessTopic, "-30", retain: true);
        (await observer.NextAsync()).AssertIs(StateTopic, OccasionalSounds.State(-30));
        await harness.PublishAsync(OccasionalSounds.LoudnessTopic, "-25");
        (await observer.NextAsync()).AssertIs(StateTopic, OccasionalSounds.State(-25));

        // On its new subscription the broker sends the server the retained set.
        await harness.Broker.DropServerAsync();
        await log.LoggedAsync<Server>($"Ignoring the retained occasional loudness -30 on {OccasionalSounds.LoudnessTopic}");
        await harness.PublishAsync(OccasionalSounds.LoudnessTopic, "-35");

        // Its connect publishes the loudness as it stands, and then only the next set's.
        (await observer.NextAsync()).AssertIs(StateTopic, OccasionalSounds.State(-25));
        (await observer.NextAsync()).AssertIs(StateTopic, OccasionalSounds.State(-35));
    }

    [Theory]
    [InlineData("-30")]
    [InlineData("not JSON")]
    [InlineData("[-30]")]
    [InlineData("""{"occasional_loudness": -5}""")]
    [InlineData("""{"occasional_loudness": "-30"}""")]
    public async Task A_settings_file_that_holds_no_loudness_from_minus_40_to_minus_10_LUFS_is_ignored_with_a_warning_until_a_set_writes_it_anew(
        string content
    )
    {
        using var log = ServerLog.Capture();
        var dataDirectory = Directory.CreateTempSubdirectory("intercom-server-tests-").FullName;
        try
        {
            await File.WriteAllTextAsync(SettingsFile(dataDirectory), content, Cancellation);
            var settings = await OccasionalSounds.TriggeredSettingsAsync();
            settings["DATA_DIR"] = dataDirectory;
            await using var harness = await ServerHarness.StartAsync(settings);

            (await harness.RetainedAsync(StateTopic)).AssertIs(StateTopic, OccasionalSounds.State(-20));
            Assert.StartsWith("Ignoring ", Assert.Single(log.Messages<ServerSettings>()));

            await harness.SetOccasionalLoudnessAsync(-33);
            Assert.True(
                JsonNode.DeepEquals(
                    OccasionalSounds.State(-33),
                    JsonNode.Parse(await File.ReadAllTextAsync(SettingsFile(dataDirectory), Cancellation))
                )
            );
        }
        finally
        {
            Directory.Delete(dataDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task A_track_whose_peaks_stand_far_above_its_loudness_plays_at_the_whole_gain_its_peaks_limited_to_minus_1_dBFS()
    {
        using var log = ServerLog.Capture();
        await using var harness = await ServerHarness.StartAsync(await OccasionalSounds.TriggeredSettingsAsync());
        await harness.SetOccasionalLoudnessAsync(-10);
        var intercom = await harness.AddDeviceAsync(SpeakerId);
        await intercom.ComeOnlineAsync();
        // A quiet tone, about −35 LUFS, and four clicks, each a few samples near −6 dBFS: held
        // down to keep its peak at −1 dBFS, its gain would stop some 25 dB short of the target.
        var format = LivePlayback.Format;
        var samples = new short[format.SampleRate];
        for (var i = 0; i < samples.Length; i++)
            samples[i] = (short)Math.Round(800 * Math.Sin(2 * Math.PI * 440 * i / format.SampleRate));
        var clicks = new[] { 4000, 8000, 12000, 15000 };
        foreach (var click in clicks)
        {
            for (var i = 0; i < 4; i++)
                samples[click + i] = (short)(i % 2 == 0 ? 16000 : -16000);
        }
        var sharp = Tracks.Wav(samples, format);
        await harness.UploadAsync("Sharp", sharp);
        await harness.SetOccasionalAsync("Sharp");
        var measured = await AmbientAudio.MeasuredAsync(sharp, format);
        var (loudness, peak) = (measured.Loudness, measured.Peak);
        var limited = Levelling.ApplyLimited(measured, -10, format.SampleRate);
        var expected = new short[measured.Pcm.Length / 2];
        for (var i = 0; i < expected.Length; i++)
            expected[i] = BinaryPrimitives.ReadInt16LittleEndian(measured.Pcm.AsSpan(2 * i));

        await harness.TriggerOccasionalAsync();
        var heard = AmbientAudio.Samples(await OccasionalSounds.NextSoundAsync(intercom));

        Assert.Equal(expected, heard);
        Assert.True(AmbientAudio.Peak(heard) <= -1, $"The sound's peak is {AmbientAudio.Peak(heard):0.00} dBFS.");
        Assert.True(limited.Reduction > 15, $"The limiter took {limited.Reduction:0.0} dB off the clicks.");
        // Ahead of the first click's look-ahead, the tone plays at the whole gain.
        var ahead = clicks[0] - (int)(format.SampleRate * Levelling.LookAhead.TotalSeconds);
        var gain = AmbientAudio.AssertOnePlayback(
            heard[..ahead],
            await AmbientAudio.DecodedAsync(sharp, format),
            fade: 0,
            fadedOut: false
        );
        Assert.InRange(gain, -10 - loudness - 0.01, -10 - loudness + 0.01);
        Assert.Contains(
            string.Create(
                CultureInfo.InvariantCulture,
                $"Playing occasional track Sharp on device {SpeakerId} at a gain of {limited.Gain:0.0} dB to -10.0 LUFS: it measures "
                    + $"{loudness:0.0} LUFS with a peak of {peak:0.0} dBFS, and the limiter takes up to {limited.Reduction:0.0} dB off it"
            ),
            log.Messages<OccasionalPlayer>()
        );
    }

    private static string SettingsFile(string dataDirectory) => Path.Combine(dataDirectory, "settings.json");
}
