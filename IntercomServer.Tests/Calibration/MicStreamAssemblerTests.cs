using System.Buffers.Binary;
using IntercomServer.Utils.Audio;

namespace IntercomServer.Tests.Calibration;

/// <summary>
/// The bench's Calibrate records an intercom's raw microphone. It comes as datagrams, each a 4-byte
/// big-endian counter and then PCM16LE mono, and each is placed by its counter: a lost one leaves
/// zeros where it belonged, a late one lands where it belongs, a duplicate is placed once. With the
/// AEC on the packets are one length; with it off, every 2048-byte block goes out as a 1468-byte
/// packet and a 580-byte one, and each is placed by that repeating pattern.
/// </summary>
public sealed class MicStreamAssemblerTests
{
    [Fact]
    public void Packets_of_one_length_are_placed_by_their_counter_whatever_order_they_arrive_in()
    {
        var stream = Ramp(4 * 512);
        var packets = Split(stream, [1024]);
        var assembler = new MicStreamAssembler();

        foreach (var index in new[] { 0, 2, 1, 3 })
            assembler.Add(packets[index]);
        var result = assembler.Assemble();

        Assert.Equal(stream, result.Samples);
        Assert.Equal([1024], result.PacketBytes);
        Assert.Equal(0, result.Missing);
        Assert.Equal(1, result.Reordered);
    }

    [Fact]
    public void A_lost_packet_leaves_zeros_where_it_belonged_and_is_counted()
    {
        var stream = Ramp(4 * 512);
        var packets = Split(stream, [1024]);
        var assembler = new MicStreamAssembler();

        foreach (var index in new[] { 0, 1, 3 })
            assembler.Add(packets[index]);
        var result = assembler.Assemble();

        Assert.Equal(stream.Length, result.Samples.Length);
        Assert.Equal(stream[..1024], result.Samples[..1024]);
        Assert.All(result.Samples[1024..1536], sample => Assert.Equal(0, sample));
        Assert.Equal(stream[1536..], result.Samples[1536..]);
        Assert.Equal(1, result.Missing);
        Assert.Equal(512, result.MissingSamples);
    }

    [Fact]
    public void A_duplicate_is_placed_once_and_counted()
    {
        var stream = Ramp(2 * 512);
        var packets = Split(stream, [1024]);
        var assembler = new MicStreamAssembler();

        assembler.Add(packets[0]);
        assembler.Add(packets[1]);
        assembler.Add(packets[1]);
        var result = assembler.Assemble();

        Assert.Equal(stream, result.Samples);
        Assert.Equal(1, result.Duplicates);
        Assert.Equal(3, result.Packets);
    }

    [Fact]
    public void The_raw_microphones_1468_and_580_byte_packets_are_placed_by_their_pattern_through_a_loss()
    {
        // Six 1024-sample blocks, as the firmware sends them with the AEC off.
        var stream = Ramp(6 * 1024);
        var packets = Split(stream, [1468, 580]);
        var assembler = new MicStreamAssembler();

        // The first packet is lost, so the stream starts at a 580-byte one, and a 1468-byte one
        // further on is lost too.
        for (var index = 1; index < packets.Count; index++)
        {
            if (index != 6)
                assembler.Add(packets[index]);
        }
        var result = assembler.Assemble();

        Assert.Equal([580, 1468], result.PacketBytes);
        Assert.Equal(new Dictionary<int, int> { [580] = 6, [1468] = 4 }, result.PayloadSizes);
        Assert.Equal(0, result.OffPattern);
        var from = 734;
        Assert.Equal(stream.Length - from, result.Samples.Length);
        Assert.Equal(stream[from..(3 * 1024)], result.Samples[..(3 * 1024 - from)]);
        Assert.All(result.Samples[(3 * 1024 - from)..(3 * 1024 + 734 - from)], s => Assert.Equal(0, s));
        Assert.Equal(stream[(3 * 1024 + 734)..], result.Samples[(3 * 1024 + 734 - from)..]);
        Assert.Equal(1, result.Missing);
        Assert.Equal(734, result.MissingSamples);
    }

    [Fact]
    public void A_packet_off_the_pattern_is_counted_and_its_size_kept_beside_the_others()
    {
        var stream = Ramp(20 * 1024);
        var packets = Split(stream, [1468, 580]);
        // One 580-byte packet comes short, as a block cut short would send it.
        packets[5] = packets[5][..(4 + 400)];
        var assembler = new MicStreamAssembler();

        foreach (var packet in packets)
            assembler.Add(packet);
        var result = assembler.Assemble();

        Assert.Equal([1468, 580], result.PacketBytes);
        Assert.Equal(new Dictionary<int, int> { [400] = 1, [580] = 19, [1468] = 20 }, result.PayloadSizes);
        Assert.Equal(1, result.OffPattern);
        Assert.Equal(stream.Length, result.Samples.Length);
    }

    [Fact]
    public void A_counter_that_falls_back_to_0_counts_as_a_restart_and_a_late_packet_does_not()
    {
        var packets = Split(Ramp(100 * 160), [320]);
        var assembler = new MicStreamAssembler();

        for (var index = 0; index < 60; index++)
        {
            if (index != 55)
                assembler.Add(packets[index]);
        }
        assembler.Add(packets[55]);
        Assert.Equal(0, assembler.Restarts);

        assembler.Add(packets[0]);
        assembler.Add(packets[1]);

        Assert.Equal(1, assembler.Restarts);
    }

    [Fact]
    public void A_stray_counter_far_from_the_others_refuses_the_stream_rather_than_allocating_it()
    {
        var packets = Split(Ramp(2 * 512), [1024]);
        var assembler = new MicStreamAssembler();
        assembler.Add(packets[0]);
        var stray = (byte[])packets[1].Clone();
        BinaryPrimitives.WriteUInt32BigEndian(stray, 4_000_000_000);
        assembler.Add(stray);

        Assert.Throws<InvalidOperationException>(() => assembler.Assemble(maxSamples: 16000 * 600));
    }

    [Fact]
    public void A_datagram_of_a_counter_alone_carries_nothing()
    {
        var assembler = new MicStreamAssembler();
        assembler.Add(new byte[4]);

        var result = assembler.Assemble();

        Assert.Empty(result.Samples);
        Assert.Equal(1, result.Datagrams);
        Assert.Equal(0, result.Packets);
    }

    private static short[] Ramp(int length) =>
        Enumerable.Range(0, length).Select(i => (short)(i % 30000 + 1)).ToArray();

    // The stream as the firmware sends it: blocks of the pattern's sum, each cut into the pattern's
    // payloads, every one behind a big-endian counter from 0.
    private static List<byte[]> Split(short[] stream, int[] pattern)
    {
        var packets = new List<byte[]>();
        var offset = 0;
        for (var counter = 0u; offset < stream.Length; counter++)
        {
            var bytes = pattern[(int)(counter % pattern.Length)];
            var packet = new byte[4 + bytes];
            BinaryPrimitives.WriteUInt32BigEndian(packet, counter);
            for (var i = 0; i < bytes / 2; i++)
                BinaryPrimitives.WriteInt16LittleEndian(packet.AsSpan(4 + i * 2), stream[offset + i]);
            offset += bytes / 2;
            packets.Add(packet);
        }

        return packets;
    }
}
