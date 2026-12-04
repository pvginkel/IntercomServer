using System.Diagnostics;
using System.Text.Json.Nodes;
using IntercomServer.Tests.Harness;
using static IntercomServer.Tests.Harness.Commands;

namespace IntercomServer.Tests;

/// <summary>
/// What the server already sends a device, the doorbell, the ring and a ChatGPT reply, pauses its
/// ambient sound: the ambient stream sends nothing from that sound's start to its end, and then
/// resumes where it stopped, with the fade-in, on the device's counter. A ChatGPT conversation's
/// stream runs from its start to its end, between its replies too, a call pauses each intercom
/// while it calls, rings or is in the call, from the ring to the call's end, and a sound that
/// replaces another keeps the pause from one to the other, as a reject keeps it from the call to
/// its tone. A device the call leaves out plays on. A pause keeps the playback's track and its
/// switch, and any stop during it ends the playback with nothing more sent, the switch off at
/// once. Of these, only the doorbell reaches a device that is no intercom, through its
/// <c>pa</c>, so the ring, the call and the reply pause an intercom. The resume's lead is
/// <c>PacingTests</c>'.
/// </summary>
public sealed class AmbientPauseTests
{
    private const string ToiletId = "0x0b0001";

    private static readonly TimeSpan TrackLength = TimeSpan.FromSeconds(1);

    // The frames of the default fade, half a second, at an intercom's 16 kHz.
    private const int IntercomFade = 8000;

    [Fact]
    public async Task The_doorbell_pauses_the_ambient_sound_which_keeps_its_track_and_switch_and_resumes_where_it_stopped_with_the_fade_in()
    {
        await using var harness = await ServerHarness.StartAsync();
        var state = HomeAssistant.StateTopic(ToiletId);
        var observer = await harness.ObserveAsync(state);
        var toilet = await harness.AddToiletAsync(ToiletId);
        (await observer.NextAsync()).AssertIs(state, HomeAssistant.Off());
        var rain = await Tracks.WhiteNoiseAsync("wav", TrackLength);
        await harness.UploadAsync("Rain", rain);
        var track = await AmbientAudio.DecodedAsync(rain, DeviceApi.ToiletFormat);

        await harness.PlayAmbientAsync(toilet);
        (await observer.NextAsync()).AssertIs(state, HomeAssistant.On("Rain"));
        var packets = await toilet.NextPacketsAsync(AmbientAudio.Packets(TimeSpan.FromSeconds(0.8)));
        await harness.RingDoorbellAsync();
        // What the stream had sent ahead, then the doorbell's first second.
        packets.AddRange(await toilet.NextPacketsAsync(AmbientAudio.Packets(TimeSpan.FromSeconds(1.5))));

        // Paused, the playback keeps its track, and its switch stays on.
        Assert.Equal("Rain", (await harness.AwaitDeviceAsync(ToiletId, _ => true)).Track);
        (await harness.RetainedAsync(state)).AssertIs(state, HomeAssistant.On("Rain"));
        packets.AddRange(
            await toilet.NextPacketsAsync(
                AmbientAudio.Packets(BuiltInSounds.DoorbellLength + TimeSpan.FromSeconds(1.5 - 1))
            )
        );
        await harness.EndAmbientAsync(toilet);
        packets.AddRange(await AmbientAudio.RestAsync(toilet));
        (await observer.NextAsync()).AssertIs(state, HomeAssistant.Off());

        AmbientAudio.AssertNumbered(packets, first: 0);
        var doorbell = await BuiltInSounds.DecodedAsync(harness, Constants.AudioFiles.Doorbell, DeviceApi.ToiletFormat);
        var (start, end) = AmbientAudio.FindSound(packets, doorbell, looped: false);
        AssertWhole(packets, start, end, doorbell);
        AssertPausedAndResumed(packets, start, end, track, AmbientAudio.Fade);
    }

    [Fact]
    public async Task The_ring_pauses_the_ambient_sound_of_an_intercom_until_the_call_is_cancelled()
    {
        await using var harness = await ServerHarness.StartAsync();
        var caller = await harness.AddDeviceAsync("0x0a0001");
        var called = await harness.AddDeviceAsync("0x0a0002");
        await caller.ComeOnlineAsync();
        await AmbientIntercomAsync(harness, called);
        var rain = await Tracks.WhiteNoiseAsync("wav", TrackLength);
        await harness.UploadAsync("Rain", rain);
        var track = await AmbientAudio.DecodedAsync(rain, LivePlayback.Format);

        await harness.PlayAmbientAsync(called);
        var packets = await called.NextPacketsAsync(IntercomPackets(TimeSpan.FromSeconds(0.8)));
        await Calls.RequestAsync(caller, called);
        // What the stream had sent ahead, then the ring's first second.
        packets.AddRange(await called.NextPacketsAsync(IntercomPackets(TimeSpan.FromSeconds(1.5))));
        await caller.ClickAsync();
        (await called.NextCommandAsync()).AssertIs("set/red_led", """{"state":"off"}""");
        packets.AddRange(await called.NextPacketsAsync(IntercomPackets(TimeSpan.FromSeconds(1.5))));
        await harness.EndAmbientAsync(called);
        packets.AddRange(await AmbientAudio.RestAsync(called));

        AmbientAudio.AssertNumbered(packets, first: 0);
        var ring = await BuiltInSounds.DecodedAsync(harness, Constants.AudioFiles.Ring, LivePlayback.Format);
        var (start, end) = AmbientAudio.FindSound(packets, ring, looped: true);
        AssertPausedAndResumed(packets, start, end, track, IntercomFade);
    }

    [Fact]
    public async Task A_call_pauses_the_ambient_sound_of_each_intercom_in_it_from_its_ring_to_its_end_and_one_the_answer_leaves_out_resumes_at_the_answer()
    {
        await using var harness = await ServerHarness.StartAsync();
        var caller = await harness.AddDeviceAsync("0x0a0001");
        var answerer = await harness.AddDeviceAsync("0x0a0002");
        var other = await harness.AddDeviceAsync("0x0a0003");
        TestDevice[] intercoms = [caller, answerer, other];
        foreach (var intercom in intercoms)
            await AmbientIntercomAsync(harness, intercom);
        // Not an intercom, so the call does not ring it.
        var toilet = await harness.AddToiletAsync(ToiletId);
        var rain = await Tracks.WhiteNoiseAsync("wav", TrackLength);
        await harness.UploadAsync("Rain", rain);
        TestDevice[] devices = [.. intercoms, toilet];

        foreach (var device in devices)
            await harness.PlayAmbientAsync(device);
        await Task.Delay(TimeSpan.FromSeconds(0.8), TestContext.Current.CancellationToken);
        var requested = Stopwatch.GetTimestamp();
        await Calls.RequestAsync(caller, answerer, other);
        // The ring plays a second before the answer, and the call a second after it.
        await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        await Calls.AnswerAsync(caller, answerer, other);
        await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        var ended = Stopwatch.GetTimestamp();
        await Calls.EndAsync(caller, caller, answerer);
        await Task.Delay(TimeSpan.FromSeconds(1.5), TestContext.Current.CancellationToken);
        var packets = new Dictionary<TestDevice, List<AudioPacket>>();
        foreach (var device in devices)
        {
            packets[device] = device.TakeArrivedPackets();
            await harness.EndAmbientAsync(device);
            packets[device].AddRange(await AmbientAudio.RestAsync(device));
        }

        foreach (var device in devices)
            AmbientAudio.AssertNumbered(packets[device], first: 0);
        var track = await AmbientAudio.DecodedAsync(rain, LivePlayback.Format);
        var ring = await BuiltInSounds.DecodedAsync(harness, Constants.AudioFiles.Ring, LivePlayback.Format);

        // The caller is sent no ring: its ambient sound stops as it places the call, and resumes
        // once the call has ended. What arrived after the click was on its way at the click.
        var resumed = packets[caller].FindIndex(packet => packet.ReceivedAt > ended);
        Assert.True(resumed > 0, "No ambient packet reached the caller after the call had ended.");
        AssertPausedAndResumed(packets[caller], resumed, resumed, track, IntercomFade);
        Assert.All(
            packets[caller].Take(resumed),
            packet => Assert.True(
                Stopwatch.GetElapsedTime(requested, packet.ReceivedAt) < TimeSpan.FromSeconds(0.5),
                $"An ambient packet reached the caller {Stopwatch.GetElapsedTime(requested, packet.ReceivedAt).TotalMilliseconds:0} ms after it placed the call."
            )
        );

        // The answerer's stays paused past the ring, until the call has ended.
        var (start, end) = AmbientAudio.FindSound(packets[answerer], ring, looped: true);
        AssertPausedAndResumed(packets[answerer], start, end, track, IntercomFade);
        Assert.True(packets[answerer][end].ReceivedAt > ended, "The answerer's ambient sound resumed during the call.");

        // The answer leaves the other rung intercom out of the call, which goes on without it.
        (start, end) = AmbientAudio.FindSound(packets[other], ring, looped: true);
        AssertPausedAndResumed(packets[other], start, end, track, IntercomFade);
        Assert.True(
            packets[other][end].ReceivedAt < ended,
            "The ambient sound of the intercom the answer left out resumed only at the call's end."
        );

        // A device the call leaves out plays on throughout: one playback, with no pause.
        AmbientAudio.AssertOnePlayback(
            AmbientAudio.Samples(packets[toilet]),
            await AmbientAudio.DecodedAsync(rain, DeviceApi.ToiletFormat),
            AmbientAudio.Fade,
            fadedOut: true
        );
    }

    [Fact]
    public async Task A_sound_that_replaces_another_keeps_the_ambient_sound_paused_from_one_to_the_other()
    {
        // At 48 kHz, which no server decodes the built-in sounds in at its start, the doorbell's
        // decode lies between its start and its first packet: unpaused there, the ambient sound
        // would play between the rejected tone and the doorbell that replaces it. The reject has
        // ended the call by then, so the sounds alone pause the caller's ambient sound.
        await using var harness = await ServerHarness.StartAsync();
        var caller = await harness.AddDeviceAsync("0x0a0001");
        var called = await harness.AddDeviceAsync("0x0a0002");
        await AmbientIntercomAsync(harness, called);
        var configuration = caller.DefaultConfiguration();
        configuration["audio_formats"]!["out"]!["sample_rate"] = DeviceApi.ToiletFormat.SampleRate;
        await AmbientIntercomAsync(harness, caller, configuration);
        var rain = await Tracks.WhiteNoiseAsync("wav", TrackLength);
        await harness.UploadAsync("Rain", rain);
        var track = await AmbientAudio.DecodedAsync(rain, DeviceApi.ToiletFormat);
        var rejected = await BuiltInSounds.DecodedAsync(harness, Constants.AudioFiles.Rejected, DeviceApi.ToiletFormat);

        await harness.PlayAmbientAsync(caller);
        var packets = await caller.NextPacketsAsync(AmbientAudio.Packets(TimeSpan.FromSeconds(0.8)));
        await Calls.RequestAsync(caller, called);
        // What the stream had sent ahead of the call, which pauses it.
        await Task.Delay(TimeSpan.FromSeconds(0.5), TestContext.Current.CancellationToken);
        packets.AddRange(caller.TakeArrivedPackets());
        await called.LongClickAsync();
        await caller.ExpectCommandsAsync(RedLed(Led.Off), RedLed(Led.Rejected));
        // Nothing of the ambient sound comes between the call and the tone. The doorbell
        // replaces the tone as it plays.
        var untilTone = await AmbientAudio.UntilSoundAsync(caller, rejected);
        Assert.True(untilTone.Count == 1, $"{untilTone.Count - 1} packets came between the call and the rejected tone.");
        packets.AddRange(untilTone);
        await harness.RingDoorbellAsync();
        packets.AddRange(
            await caller.NextPacketsAsync(AmbientAudio.Packets(BuiltInSounds.DoorbellLength + TimeSpan.FromSeconds(1.5)))
        );
        await harness.EndAmbientAsync(caller);
        packets.AddRange(await AmbientAudio.RestAsync(caller));

        AmbientAudio.AssertNumbered(packets, first: 0);
        var doorbell = await BuiltInSounds.DecodedAsync(harness, Constants.AudioFiles.Doorbell, DeviceApi.ToiletFormat);
        var (rejectedStart, rejectedEnd) = AmbientAudio.FindSound(packets, rejected, looped: false);
        var (doorbellStart, doorbellEnd) = AmbientAudio.FindSound(packets, doorbell, looped: false);
        Assert.True(
            doorbellStart == rejectedEnd,
            $"Packets {rejectedEnd} to {doorbellStart} lie between the rejected tone's last and the doorbell's first."
        );
        AssertWhole(packets, doorbellStart, doorbellEnd, doorbell);
        AssertPausedAndResumed(packets, rejectedStart, doorbellEnd, track, AmbientAudio.Fade);
    }

    [Fact]
    public async Task A_ChatGPT_reply_s_stream_pauses_the_ambient_sound_from_its_start_to_its_end_between_its_replies_too()
    {
        await using var harness = await ServerHarness.StartAsync();
        var device = await harness.AddDeviceAsync("0x0a0001");
        await AmbientIntercomAsync(harness, device);
        var rain = await Tracks.WhiteNoiseAsync("wav", TrackLength);
        await harness.UploadAsync("Rain", rain);
        var track = await AmbientAudio.DecodedAsync(rain, LivePlayback.Format);

        await harness.PlayAmbientAsync(device);
        var packets = await device.NextPacketsAsync(IntercomPackets(TimeSpan.FromSeconds(0.8)));
        packets.AddRange(device.TakeArrivedPackets());
        await using var reply = LivePlayback.Start(harness, device);
        var started = Stopwatch.GetTimestamp();

        // The stream pauses the ambient sound from its start, before it has audio to send: what
        // arrives in the second that follows was on its way at the start.
        await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        var arrived = device.TakeArrivedPackets();
        Assert.All(
            arrived,
            packet => Assert.True(
                Stopwatch.GetElapsedTime(started, packet.ReceivedAt) < TimeSpan.FromSeconds(0.5),
                $"An ambient packet arrived {Stopwatch.GetElapsedTime(started, packet.ReceivedAt).TotalMilliseconds:0} ms after the reply's stream started."
            )
        );
        packets.AddRange(arrived);

        // Two replies, a second of silence between them as between two turns.
        reply.Append(10);
        packets.AddRange(await device.NextPacketsAsync(10));
        await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        reply.Append(10);
        packets.AddRange(await device.NextPacketsAsync(10));
        await reply.CompleteAsync();
        packets.AddRange(await device.NextPacketsAsync(IntercomPackets(TimeSpan.FromSeconds(1.5))));
        await harness.EndAmbientAsync(device);
        packets.AddRange(await AmbientAudio.RestAsync(device));

        AmbientAudio.AssertNumbered(packets, first: 0);
        var replies = new byte[20 * LivePlayback.ChunkBytes];
        var (start, end) = AmbientAudio.FindSound(packets, replies, looped: false);
        AssertWhole(packets, start, end, replies);
        AssertPausedAndResumed(packets, start, end, track, IntercomFade);
    }

    [Theory]
    [InlineData("switch")]
    [InlineData("routes")]
    [InlineData("cap")]
    [InlineData("offline")]
    [InlineData("removal")]
    [InlineData("shutdown")]
    public async Task A_stop_during_the_pause_ends_the_playback_with_nothing_more_sent_and_turns_the_switch_off_at_once(
        string stop
    )
    {
        // The cap, counted from the sound's start, comes during the doorbell.
        var settings = new Dictionary<string, string?>();
        if (stop == "cap")
            settings["AMBIENT_CAP_SECONDS"] = "2";
        await using var harness = await ServerHarness.StartAsync(settings);
        var state = HomeAssistant.StateTopic(ToiletId);
        var observer = await harness.ObserveAsync(state);
        var toilet = await harness.AddToiletAsync(ToiletId);
        (await observer.NextAsync()).AssertIs(state, HomeAssistant.Off());
        var rain = await Tracks.WhiteNoiseAsync("wav", TrackLength);
        await harness.UploadAsync("Rain", rain);
        var track = await AmbientAudio.DecodedAsync(rain, DeviceApi.ToiletFormat);
        var doorbell = await BuiltInSounds.DecodedAsync(harness, Constants.AudioFiles.Doorbell, DeviceApi.ToiletFormat);

        await harness.PlayAmbientAsync(toilet);
        (await observer.NextAsync()).AssertIs(state, HomeAssistant.On("Rain"));
        var packets = await toilet.NextPacketsAsync(AmbientAudio.Packets(TimeSpan.FromSeconds(0.6)));
        await harness.RingDoorbellAsync();
        packets.AddRange(await AmbientAudio.UntilSoundAsync(toilet, doorbell));

        await (
            stop switch
            {
                "switch" => harness.SwitchAsync(ToiletId, "OFF"),
                "routes" => harness.EndAmbientAsync(toilet),
                "offline" => toilet.PublishStateAsync(online: false),
                // Its configuration kept, the device still has an endpoint to send to.
                "removal" => toilet.PublishAsync("state", null, retain: true),
                "shutdown" => harness.StopServerAsync(),
                _ => Task.CompletedTask,
            }
        );
        // A removed device's state is emptied, and its playback's end publishes nothing.
        if (stop == "removal")
            (await observer.NextAsync()).AssertIs(state, "");
        else
            (await observer.NextAsync()).AssertIs(state, HomeAssistant.Off());
        var off = Stopwatch.GetTimestamp();
        packets.AddRange(await AmbientAudio.RestAsync(toilet));

        AmbientAudio.AssertNumbered(packets, first: 0);
        var (start, end) = AmbientAudio.FindSound(packets, doorbell, looped: false);
        AssertWhole(packets, start, end, doorbell);
        Assert.True(end == packets.Count, $"{packets.Count - end} packets followed the doorbell.");
        Assert.True(packets[^1].ReceivedAt > off, "The switch went off only once the doorbell had ended.");
        AmbientAudio.AssertOnePlayback(
            AmbientAudio.Samples(packets.Take(start)),
            track,
            AmbientAudio.Fade,
            fadedOut: false
        );
    }

    // Connects an intercom whose ambient sound the routes start, and returns once the server has read it.
    private static async Task AmbientIntercomAsync(
        ServerHarness harness,
        TestDevice device,
        JsonObject? configuration = null
    )
    {
        await device.PublishConfigurationAsync(configuration ?? device.DefaultConfiguration());
        await device.PublishStateAsync();
        await harness.AwaitDeviceAsync(device.DeviceId, listed => listed.Online);
    }

    // The datagrams of `length` of audio to an intercom: one each 20 ms.
    private static int IntercomPackets(TimeSpan length) => (int)(length / LivePlayback.ChunkLength);

    // Asserts packets[start..end] carry the whole of `sound`, and nothing else.
    private static void AssertWhole(List<AudioPacket> packets, int start, int end, byte[] sound) =>
        Assert.Equal(sound.Length, packets.Skip(start).Take(end - start).Sum(packet => packet.Payload.Length));

    // Asserts that the ambient sound's packets around packets[start..end], another sound's, are
    // one playback of `track` that stopped where that sound began, at full level, and resumed
    // where it stopped, with the fade-in, at the same gain, and faded out at its stop.
    private static void AssertPausedAndResumed(List<AudioPacket> packets, int start, int end, short[] track, int fade)
    {
        var before = AmbientAudio.Samples(packets.Take(start));
        var after = AmbientAudio.Samples(packets.Skip(end));
        var gain = AmbientAudio.AssertOnePlayback(before, track, fade, fadedOut: false);
        var resumed = AmbientAudio.AssertOnePlayback(after, track, fade, fadedOut: true, from: before.Length);
        Assert.InRange(resumed, gain - 0.01, gain + 0.01);
    }
}
