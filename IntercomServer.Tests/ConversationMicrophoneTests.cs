using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using IntercomServer.ChatGpt;
using IntercomServer.ChatGpt.Audio;
using IntercomServer.Tests.Harness;
using IntercomServer.Utils;

namespace IntercomServer.Tests;

/// <summary>
/// A ChatGPT conversation's microphone reaches the model whole. It is kept from the moment the
/// conversation opens, before its session is up, and handed on in the order the device's counter
/// gives: a packet that comes after a later one stays out of the model's input, and it and the
/// packets lost are counted. One line per conversation gives the packets and their levels, and
/// holds no audio. The noise gate hands the model one unbroken stream at the microphone's own
/// rate, as many bytes as it takes, silence while it is closed. An opening carries the speech's
/// onset and its run-up in their place, and the gate closes after the hold time below its
/// threshold. These drive the real microphone over UDP on localhost, and the real gate; the
/// session that takes the microphone needs OpenAI, which the suite does not cover.
/// </summary>
public sealed class ConversationMicrophoneTests
{
    private const int SampleRate = 16000;
    private const string DeviceId = "0x0a0001";

    // 20 ms at 16 kHz.
    private const int PacketSamples = 320;

    private static readonly ChatGptConfiguration GateOff = new() { MicGateThreshold = 0 };

    [Fact]
    public async Task The_microphone_is_kept_from_the_conversation_s_opening_and_handed_on_in_the_device_s_order()
    {
        using var server = new UdpAudioServer(0);
        using var device = new MicrophoneDevice(server);
        var microphone = new Microphone(server, device.Endpoint, DeviceId, SampleRate, GateOff);
        var arrived = Arrivals(server);

        for (var index = 0u; index < 5; index++)
            await device.SendAsync(index, Pcm(100 * (int)(index + 1)));
        for (var packet = 0; packet < 5; packet++)
            await Timeouts.NextAsync(arrived, "a microphone packet at the server");

        // All five reached the server before anything read the microphone.
        var packets = await ReadAsync(microphone, 5);

        var sent = Enumerable.Range(1, 5).Select(packet => Pcm(100 * packet)).ToList();
        Assert.Equal(sent, packets.Select(packet => packet.Received));
        Assert.Equal(sent, packets.Select(packet => packet.ModelInput));
    }

    [Fact]
    public async Task A_packet_behind_a_later_one_stays_out_of_the_model_s_input_and_the_line_counts_it_and_those_lost()
    {
        using var log = ServerLog.Capture();
        using var server = new UdpAudioServer(0);
        using var device = new MicrophoneDevice(server);
        using var other = new MicrophoneDevice(server);
        var microphone = new Microphone(server, device.Endpoint, DeviceId, SampleRate, GateOff);

        uint[] indices = [0, 1, 3, 2, 4, 7];
        foreach (var index in indices)
        {
            await device.SendAsync(index, Pcm(100 * (int)(index + 1)));

            // Neither another endpoint's datagram nor one without whole samples is the device's
            // microphone.
            await other.SendAsync(index, Pcm(30000));
            await device.SendRawAsync(new byte[4]);
            await device.SendRawAsync(new byte[4 + 3]);
        }

        var packets = await ReadAsync(microphone, indices.Length);
        microphone.Stop();
        microphone.LogSummary();

        Assert.Equal(
            indices.Select(index => Pcm(100 * (int)(index + 1))),
            packets.Select(packet => packet.Received)
        );
        Assert.Equal(
            indices.Select(index => index == 2 ? null : Pcm(100 * (int)(index + 1))),
            packets.Select(packet => packet.ModelInput)
        );
        Assert.Equal(
            new[]
            {
                "The microphone of 0x0a0001 sent 6 packets in the conversation, 3 lost and 1 out of order; "
                    + "their RMS was 100 at the 10th percentile, 300 at the median, 800 at the 90th and 800 at most",
            },
            log.Messages<Microphone>()
        );
    }

    [Fact]
    public async Task After_the_microphone_stops_it_hands_on_nothing_more_and_its_line_says_it_sent_no_packets()
    {
        using var log = ServerLog.Capture();
        using var server = new UdpAudioServer(0);
        using var device = new MicrophoneDevice(server);
        var microphone = new Microphone(server, device.Endpoint, DeviceId, SampleRate, GateOff);
        var arrived = Arrivals(server);

        await device.SendAsync(0, Pcm(100));
        await Timeouts.NextAsync(arrived, "a microphone packet at the server");
        microphone.Stop();
        await device.SendAsync(1, Pcm(100));
        await Timeouts.NextAsync(arrived, "a microphone packet at the server");

        Assert.Empty(await ReadAsync(microphone, 1));
        microphone.LogSummary();
        Assert.Equal(
            new[] { "The microphone of 0x0a0001 sent no packets in the conversation" },
            log.Messages<Microphone>()
        );
    }

    [Fact]
    public async Task The_model_is_handed_the_gate_s_stream_which_opens_at_the_default_threshold_of_500()
    {
        using var log = ServerLog.Capture();
        using var server = new UdpAudioServer(0);
        using var device = new MicrophoneDevice(server);
        var microphone = new Microphone(
            server,
            device.Endpoint,
            DeviceId,
            SampleRate,
            new ChatGptConfiguration()
        );

        // Below the threshold, then the default attack time of 60 ms at it.
        int[] amplitudes = [499, 499, 500, 500, 500];
        for (var index = 0; index < amplitudes.Length; index++)
            await device.SendAsync((uint)index, Pcm(amplitudes[index]));

        var packets = await ReadAsync(microphone, amplitudes.Length);

        // The gate is closed, and what it hands on is the delay of its look-back, both silence.
        Assert.All(packets, packet => Assert.Equal(new byte[packet.Received.Length], packet.ModelInput));
        Assert.Equal(
            new[] { "Mic gate started accepting audio for 0x0a0001 (rms 500, threshold 500)" },
            log.Messages<Microphone>()
        );
    }

    [Fact]
    public void The_gate_hands_on_as_many_bytes_as_it_takes_and_silence_while_closed()
    {
        var gate = Gate();

        // Odd sizes first, then enough packets that the input runs past the gate's 140 ms delay
        // (2,240 samples): from there on, what it hands on is its own input, held back as silence.
        int[] sampleCounts = [PacketSamples, 160, 7, 734, 1, .. Enumerable.Repeat(PacketSamples, 8)];

        foreach (var samples in sampleCounts)
            Assert.Equal(new byte[samples * 2], gate.Process(Pcm(999, samples)));

        Assert.False(gate.IsOpen);
    }

    [Fact]
    public void A_loud_run_shorter_than_the_attack_time_does_not_open_the_gate()
    {
        var gate = Gate();

        // Two loud runs of 40 ms, then quiet past the gate's 140 ms delay, so what it hands on
        // covers the loud runs; the quiet stays shorter than the hold, so a wrongly opened gate
        // would still be open.
        byte[][] packets =
        [
            Pcm(100),
            Pcm(5000),
            Pcm(5000),
            Pcm(100),
            Pcm(5000),
            Pcm(5000),
            .. Enumerable.Range(0, 8).Select(_ => Pcm(100)),
        ];

        foreach (var packet in packets)
            Assert.Equal(new byte[packet.Length], gate.Process(packet));

        Assert.False(gate.IsOpen);
    }

    [Fact]
    public void An_opening_passes_the_onset_and_its_run_up_in_place_rides_out_a_pause_and_closes_after_the_hold_time()
    {
        var gate = Gate();

        // 20 ms packets: quiet, speech, a pause shorter than the hold, speech, then quiet. Each
        // packet's amplitude is its own, so audio shifted or repeated in the stream shows.
        var input = new List<byte[]>();
        for (var packet = 0; packet < 45; packet++)
        {
            var speech = packet is >= 10 and < 15 or >= 20 and < 25;
            input.Add(Pcm((speech ? 2000 : 100) + packet));
        }

        var output = input.Select(packet => gate.Process(packet)).ToList();

        // The gate opens on the third packet of speech, after the attack time of 60 ms, and hands
        // on the 140 ms of its attack and pre-roll behind the microphone: from the packet that
        // opens it, the five before the speech pass too. It closes on the tenth quiet packet
        // after the speech, 200 ms, which still passes.
        const int delay = 7;
        var expected = Enumerable
            .Range(0, input.Count)
            .Select(step =>
            {
                var packet = step - delay;
                return packet is >= 5 and <= 34 ? input[packet] : new byte[input[step].Length];
            });
        Assert.Equal(expected, output);
        Assert.False(gate.IsOpen);
    }

    [Fact]
    public void Packets_of_mixed_sizes_pass_in_place_with_no_splice()
    {
        var gate = Gate();

        // Packets of 15, 25, 35, 21 and 29 ms in turn, as the intercom's sends vary: quiet, speech
        // in packets 12 to 21, then quiet. No sample's value recurs within 900 samples, so audio
        // repeated or shifted in the stream shows.
        int[] sizes = [240, 400, 560, 336, 464];
        var starts = new List<int> { 0 };
        for (var packet = 0; packet < 40; packet++)
            starts.Add(starts[^1] + sizes[packet % sizes.Length]);

        var stream = new short[starts[^1]];
        for (var packet = 0; packet < 40; packet++)
        {
            for (var sample = starts[packet]; sample < starts[packet + 1]; sample++)
            {
                var magnitude = (packet is >= 12 and < 22 ? 2000 : 0) + sample % 900;
                stream[sample] = (short)(sample % 2 == 0 ? magnitude : -magnitude);
            }
        }

        var input = Enumerable
            .Range(0, 40)
            .Select(packet => Samples(stream.AsSpan(starts[packet]..starts[packet + 1])))
            .ToList();
        var output = input.Select(packet => gate.Process(packet)).ToList();

        // The gate opens on packet 14, the third of speech, whose run reaches the attack time of
        // 60 ms (1,360 samples), and closes on packet 29, the eighth quiet one, whose run reaches
        // the hold of 200 ms (3,360 samples). What it hands on runs its 140 ms of attack and
        // pre-roll behind the microphone, and from the packet that opens it the 140 ms before
        // that packet pass too.
        const int delay = 2240;
        var expected = new short[stream.Length];
        for (var sample = starts[14] - delay; sample < starts[30]; sample++)
            expected[sample + delay] = stream[sample];

        Assert.Equal(input.Select(packet => packet.Length), output.Select(packet => packet.Length));
        Assert.Equal(Samples(expected), output.SelectMany(packet => packet).ToArray());
        Assert.False(gate.IsOpen);
    }

    // A threshold of 1000, an attack time of 60 ms, a hold of 200 ms and a pre-roll of 80 ms.
    private static MicrophoneGate Gate() => new(SampleRate, 1000, 60, 200, 80);

    // A packet of 16-bit samples at an amplitude, their sign alternating, whose RMS is the
    // amplitude.
    private static byte[] Pcm(int amplitude, int samples = PacketSamples)
    {
        var bytes = new byte[samples * 2];
        for (var sample = 0; sample < samples; sample++)
            BinaryPrimitives.WriteInt16LittleEndian(
                bytes.AsSpan(sample * 2),
                (short)(sample % 2 == 0 ? amplitude : -amplitude)
            );
        return bytes;
    }

    // 16-bit samples as little-endian PCM.
    private static byte[] Samples(ReadOnlySpan<short> samples)
    {
        var bytes = new byte[samples.Length * 2];
        for (var sample = 0; sample < samples.Length; sample++)
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(sample * 2), samples[sample]);
        return bytes;
    }

    // Subscribed after the microphone, so a datagram observed here has reached the microphone.
    private static ChannelReader<byte[]> Arrivals(UdpAudioServer server)
    {
        var arrived = Channel.CreateUnbounded<byte[]>();
        server.Data += (_, e) => arrived.Writer.TryWrite(e.Data);
        return arrived.Reader;
    }

    // Reads the microphone until it has handed on the count of packets, or it ends.
    private static async Task<List<MicrophonePacket>> ReadAsync(Microphone microphone, int count)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );
        timeout.CancelAfter(Timeouts.Observe);

        var packets = new List<MicrophonePacket>();
        await foreach (var packet in microphone.ReadAllAsync(timeout.Token))
        {
            packets.Add(packet);
            if (packets.Count == count)
                break;
        }

        return packets;
    }

    // A device's microphone: datagrams of a 4-byte big-endian packet index and the PCM.
    private sealed class MicrophoneDevice(UdpAudioServer server) : IDisposable
    {
        private readonly UdpClient _udp = new(new IPEndPoint(IPAddress.Loopback, 0));
        private readonly IPEndPoint _server = new(IPAddress.Loopback, server.LocalEndPoint.Port);

        public IPEndPoint Endpoint => (IPEndPoint)_udp.Client.LocalEndPoint!;

        public async Task SendAsync(uint index, byte[] pcm)
        {
            var datagram = new byte[4 + pcm.Length];
            BinaryPrimitives.WriteUInt32BigEndian(datagram, index);
            pcm.CopyTo(datagram, 4);
            await SendRawAsync(datagram);
        }

        public async Task SendRawAsync(byte[] datagram) =>
            await _udp.SendAsync(datagram, _server, TestContext.Current.CancellationToken);

        public void Dispose() => _udp.Dispose();
    }
}
