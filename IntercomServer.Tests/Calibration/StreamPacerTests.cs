using System.Buffers.Binary;
using IntercomServer.Utils.Audio;

namespace IntercomServer.Tests.Calibration;

/// <summary>
/// The bench's Calibrate plays its sweeps as IntercomServer sends a stream: 20 ms datagrams behind
/// a big-endian counter from 0, the first 500 ms over the first 100 ms and then real time, 500 ms
/// ahead. A datagram more than 60 ms late moves the schedule on rather than bursting to catch up.
/// </summary>
public sealed class StreamPacerTests
{
    [Fact]
    public void The_first_500_ms_go_out_over_100_ms_and_the_rest_500_ms_ahead_of_real_time()
    {
        Assert.Equal(TimeSpan.Zero, StreamPacer.Due(0));
        Assert.Equal(TimeSpan.FromMilliseconds(4), StreamPacer.Due(1));
        Assert.Equal(TimeSpan.FromMilliseconds(96), StreamPacer.Due(24));
        // 4 ms apart until real time, 500 ms behind, catches up after datagram 31.
        Assert.Equal(TimeSpan.FromMilliseconds(124), StreamPacer.Due(31));
        Assert.Equal(TimeSpan.FromMilliseconds(140), StreamPacer.Due(32));
        Assert.Equal(TimeSpan.FromMilliseconds(1500), StreamPacer.Due(100));
    }

    [Fact]
    public void A_datagram_ahead_of_its_time_waits_for_it()
    {
        var pacer = new StreamPacer();

        Assert.Equal(TimeSpan.FromMilliseconds(500), pacer.DelayBefore(100, TimeSpan.FromMilliseconds(1000)));
        Assert.Equal(0, pacer.Stalls);
    }

    [Fact]
    public void A_datagram_late_by_up_to_60_ms_goes_at_once_and_keeps_the_schedule()
    {
        var pacer = new StreamPacer();

        Assert.Equal(TimeSpan.Zero, pacer.DelayBefore(100, TimeSpan.FromMilliseconds(1550)));
        Assert.Equal(TimeSpan.FromMilliseconds(20), pacer.DelayBefore(101, TimeSpan.FromMilliseconds(1500)));
        Assert.Equal(0, pacer.Stalls);
    }

    [Fact]
    public void A_datagram_late_by_more_than_60_ms_is_a_stall_and_moves_the_schedule_by_how_late_it_is()
    {
        var pacer = new StreamPacer();

        Assert.Equal(TimeSpan.Zero, pacer.DelayBefore(100, TimeSpan.FromMilliseconds(1700)));
        Assert.Equal(1, pacer.Stalls);

        // Due at 1520 ms before, 1720 ms now.
        Assert.Equal(TimeSpan.FromMilliseconds(20), pacer.DelayBefore(101, TimeSpan.FromMilliseconds(1700)));
    }

    [Fact]
    public void The_stream_goes_out_in_datagrams_of_one_length_behind_a_big_endian_counter_from_0()
    {
        var pcm = Enumerable.Range(1, 750).Select(i => (short)-i).ToArray();

        var datagrams = StreamPacer.Frame(pcm, 320);

        Assert.Equal(3, datagrams.Length);
        Assert.All(datagrams, d => Assert.Equal(4 + 640, d.Length));
        Assert.Equal([0u, 1u, 2u], datagrams.Select(d => BinaryPrimitives.ReadUInt32BigEndian(d)));
        Assert.Equal(-1, BinaryPrimitives.ReadInt16LittleEndian(datagrams[0].AsSpan(4)));
        Assert.Equal(-321, BinaryPrimitives.ReadInt16LittleEndian(datagrams[1].AsSpan(4)));
        // The last 110 samples, then silence.
        Assert.Equal(-750, BinaryPrimitives.ReadInt16LittleEndian(datagrams[2].AsSpan(4 + 109 * 2)));
        Assert.All(datagrams[2][(4 + 110 * 2)..], b => Assert.Equal(0, b));
    }
}
