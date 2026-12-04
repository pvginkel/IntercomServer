using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using IntercomServer.ChatGpt.Audio;
using IntercomServer.Tests.Harness;
using IntercomServer.Utils;

namespace IntercomServer.Tests;

/// <summary>
/// A ChatGPT conversation's microphone reaches the model whole. It is kept from the moment the
/// conversation opens, before its session is up, and handed on in the order the device's counter
/// gives: a packet that comes after a later one stays out of the model's input, and it and the
/// packets lost are counted. The model is handed every other packet as it arrived, loud or quiet,
/// whatever its size. One line per conversation gives the packets and their levels, and holds no
/// audio. These drive the real microphone over UDP on localhost; the session that takes the
/// microphone needs OpenAI, which the suite does not cover.
/// </summary>
public sealed class ConversationMicrophoneTests
{
    private const string DeviceId = "0x0a0001";

    // 20 ms at 16 kHz.
    private const int PacketSamples = 320;

    [Fact]
    public async Task The_microphone_is_kept_from_the_conversation_s_opening_and_handed_on_in_the_device_s_order()
    {
        using var server = new UdpAudioServer(0);
        using var device = new MicrophoneDevice(server);
        var microphone = new Microphone(server, device.Endpoint, DeviceId);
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
        var microphone = new Microphone(server, device.Endpoint, DeviceId);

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
        var microphone = new Microphone(server, device.Endpoint, DeviceId);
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
    public async Task The_model_is_handed_each_packet_as_it_arrived_loud_or_quiet_whatever_its_size()
    {
        using var log = ServerLog.Capture();
        using var server = new UdpAudioServer(0);
        using var device = new MicrophoneDevice(server);
        var microphone = new Microphone(server, device.Endpoint, DeviceId);

        // Silence, quiet, loud and quiet again, in packets of odd sizes as well as 20 ms ones.
        (int Amplitude, int Samples)[] sent =
        [
            (0, PacketSamples),
            (100, 160),
            (499, 7),
            (5000, 734),
            (5000, 1),
            (20000, PacketSamples),
            (100, PacketSamples),
        ];
        for (var index = 0; index < sent.Length; index++)
            await device.SendAsync((uint)index, Pcm(sent[index].Amplitude, sent[index].Samples));

        var packets = await ReadAsync(microphone, sent.Length);

        var pcm = sent.Select(packet => Pcm(packet.Amplitude, packet.Samples)).ToList();
        Assert.Equal(pcm, packets.Select(packet => packet.Received));
        Assert.Equal(pcm, packets.Select(packet => packet.ModelInput));
        Assert.Empty(log.Messages<Microphone>());
    }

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
