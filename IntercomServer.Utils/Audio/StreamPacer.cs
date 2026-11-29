using System.Buffers.Binary;

namespace IntercomServer.Utils.Audio;

/// <summary>
/// Paces a stream to an intercom as IntercomServer paces one, after the echo test's
/// <c>send_stream</c> (Intercom's <c>tools/echo-test/capture.py</c>): 20 ms of audio a datagram,
/// each a 4-byte big-endian counter from 0 and then PCM16LE mono. The first 500 ms go out over the
/// first 100 ms, and the rest in real time, 500 ms ahead. A datagram that goes out more than 60 ms
/// after it was due is a stall: the schedule moves on by how late it is, so the sender does not
/// burst to catch up.
/// </summary>
public sealed class StreamPacer
{
    public static readonly TimeSpan DatagramLength = TimeSpan.FromMilliseconds(20);
    public static readonly TimeSpan Lead = TimeSpan.FromMilliseconds(500);
    public static readonly TimeSpan LeadSpread = TimeSpan.FromMilliseconds(100);
    public static readonly TimeSpan StallReset = TimeSpan.FromMilliseconds(60);

    private static readonly long LeadDatagrams = Lead.Ticks / DatagramLength.Ticks;

    private TimeSpan _shift;

    /// <summary>The stalls so far.</summary>
    public int Stalls { get; private set; }

    /// <summary>When datagram <paramref name="index"/> is due, from the stream's start, before any stall.</summary>
    public static TimeSpan Due(int index) =>
        TimeSpan.FromTicks(
            Math.Max(
                LeadSpread.Ticks * index / LeadDatagrams,
                DatagramLength.Ticks * index - Lead.Ticks
            )
        );

    /// <summary>
    /// How long to wait before sending datagram <paramref name="index"/>, <paramref name="elapsed"/>
    /// after the stream's start. Called once for each datagram, in order; a late one moves the
    /// schedule.
    /// </summary>
    public TimeSpan DelayBefore(int index, TimeSpan elapsed)
    {
        var due = _shift + Due(index);
        if (due > elapsed)
            return due - elapsed;

        if (elapsed - due > StallReset)
        {
            _shift += elapsed - due;
            Stalls++;
        }

        return TimeSpan.Zero;
    }

    /// <summary>
    /// The stream as datagrams of <paramref name="samplesPerDatagram"/> samples, each behind its
    /// big-endian counter from 0. The last is filled out with silence, so every datagram is one
    /// length, as the firmware's stream buffer places them best.
    /// </summary>
    public static byte[][] Frame(ReadOnlySpan<short> pcm, int samplesPerDatagram)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(samplesPerDatagram);

        var count = (pcm.Length + samplesPerDatagram - 1) / samplesPerDatagram;
        var datagrams = new byte[count][];

        for (var index = 0; index < count; index++)
        {
            var datagram = new byte[4 + samplesPerDatagram * 2];
            BinaryPrimitives.WriteUInt32BigEndian(datagram, (uint)index);

            var chunk = pcm.Slice(
                index * samplesPerDatagram,
                Math.Min(samplesPerDatagram, pcm.Length - index * samplesPerDatagram)
            );
            for (var i = 0; i < chunk.Length; i++)
                BinaryPrimitives.WriteInt16LittleEndian(datagram.AsSpan(4 + i * 2), chunk[i]);

            datagrams[index] = datagram;
        }

        return datagrams;
    }
}
