using System.Buffers.Binary;

namespace IntercomServer.Utils.Audio;

/// <summary>
/// Puts an intercom's microphone stream back together from its UDP datagrams, each a 4-byte
/// big-endian counter, then PCM16LE mono (the firmware's <c>Device::send_audio</c>). Each packet is
/// placed by its counter, so a lost packet leaves zeros where it belonged and a late one lands where
/// it belongs, as the echo test's <c>reassemble_stream</c> does (Intercom's
/// <c>tools/echo-test/capture.py</c>).
/// </summary>
/// <remarks>
/// <para>
/// The firmware cuts each block of microphone audio into datagrams of at most 1468 bytes of PCM. With
/// the AEC on, a block is the AFE's 512-sample fetch, one 1024-byte packet. With it off, the raw
/// microphone, a block is two of the AFE's 512-frame feed reads, 2048 bytes, and goes out as a
/// 1468-byte packet and a 580-byte one, in equal numbers. The echo test's placement, every packet at
/// the most common payload's length, would place that stream wrong. So the sizes are taken as a
/// pattern that repeats with the counter: the shortest period whose every phase has one size. One
/// size is the period of one, and then this places as the echo test does.
/// </para>
/// <para>
/// Unlike the echo test, a packet longer than its place is cut to it, as the firmware's stream
/// buffer cuts one. Thread-safe: the datagrams arrive on a socket's receive loop.
/// </para>
/// </remarks>
public sealed class MicStreamAssembler
{
    /// <summary>
    /// A counter this far below the highest seen is not a late packet but a stream that started
    /// over: switching the recording on resets the device's counter to 0, even while it records.
    /// </summary>
    public const int RestartThreshold = 50;

    /// <summary>The longest period of packet sizes looked for.</summary>
    public const int MaxPeriod = 8;

    private readonly Lock _syncRoot = new();
    private readonly List<(uint Counter, byte[] Payload)> _packets = [];
    private int _datagrams;
    private long _highest = -1;
    private int _restarts;

    /// <summary>The packets added so far, a datagram of a counter alone not counted.</summary>
    public int Packets
    {
        get
        {
            lock (_syncRoot)
                return _packets.Count;
        }
    }

    /// <summary>How often the counter fell back by more than <see cref="RestartThreshold"/>.</summary>
    public int Restarts
    {
        get
        {
            lock (_syncRoot)
                return _restarts;
        }
    }

    public void Add(ReadOnlySpan<byte> datagram)
    {
        lock (_syncRoot)
        {
            _datagrams++;

            if (datagram.Length <= 4)
                return;

            // A restart counts once: the stream that started over is the one followed from then on.
            var counter = BinaryPrimitives.ReadUInt32BigEndian(datagram);
            if (counter + (long)RestartThreshold < _highest)
            {
                _restarts++;
                _highest = counter;
            }
            _highest = Math.Max(_highest, counter);

            _packets.Add((counter, datagram[4..].ToArray()));
        }
    }

    /// <summary>
    /// The stream from the lowest counter to the highest, with what was missing. Throws when it
    /// would be longer than <paramref name="maxSamples"/>, as a stray counter far from the others
    /// makes it.
    /// </summary>
    public MicStream Assemble(long maxSamples = int.MaxValue)
    {
        List<(uint Counter, byte[] Payload)> packets;
        int datagrams;
        int restarts;
        lock (_syncRoot)
        {
            packets = [.. _packets];
            datagrams = _datagrams;
            restarts = _restarts;
        }

        if (packets.Count == 0)
            return new MicStream([], datagrams, 0, [], new Dictionary<int, int>(), 0, 0, -1, 0, 0, 0, 0, restarts);

        // The first packet of each counter; a later one is a duplicate.
        var unique = new Dictionary<uint, byte[]>();
        foreach (var (counter, payload) in packets)
            unique.TryAdd(counter, payload);

        long first = unique.Keys.Min();
        long last = unique.Keys.Max();
        var pattern = SizePattern(unique, first);
        var period = pattern.Length;
        var periodSamples = pattern.Sum() / 2;

        // Where the packet k counters after the first starts, in samples.
        var within = new long[period + 1];
        for (var i = 0; i < period; i++)
            within[i + 1] = within[i] + pattern[i] / 2;
        long Start(long k) => k / period * periodSamples + within[k % period];
        long Slot(long k) => pattern[k % period] / 2;

        var length = Start(last - first) + Slot(last - first);
        if (length > maxSamples)
        {
            throw new InvalidOperationException(
                $"The microphone's packet counters run from {first} to {last}, "
                    + $"{length} samples, more than the {maxSamples} expected"
            );
        }

        var samples = new short[length];
        var seen = new HashSet<uint>();
        var duplicates = 0;
        var reordered = 0;
        var offPattern = 0;
        long? previous = null;
        foreach (var (counter, payload) in packets)
        {
            if (!seen.Add(counter))
            {
                duplicates++;
                continue;
            }

            if (payload.Length != pattern[(counter - first) % period])
                offPattern++;

            if (previous != null && counter < previous)
                reordered++;
            previous = previous == null ? counter : Math.Max(previous.Value, counter);

            var k = counter - first;
            var position = Start(k);
            var count = Math.Min(payload.Length / 2, Slot(k));
            for (var i = 0; i < count; i++)
                samples[position + i] = BinaryPrimitives.ReadInt16LittleEndian(payload.AsSpan(i * 2));
        }

        long missingSamples = 0;
        for (var counter = first; counter <= last; counter++)
        {
            if (!unique.ContainsKey((uint)counter))
                missingSamples += Slot(counter - first);
        }

        var sizes = packets
            .GroupBy(p => p.Payload.Length)
            .OrderBy(group => group.Key)
            .ToDictionary(group => group.Key, group => group.Count());

        return new MicStream(
            samples,
            datagrams,
            packets.Count,
            pattern,
            sizes,
            offPattern,
            first,
            last,
            (int)(last - first + 1 - unique.Count),
            missingSamples,
            duplicates,
            reordered,
            restarts
        );
    }

    // The payload sizes by counter, from the first counter on: the shortest period whose every phase
    // has one size in at least 95% of its packets. Without one, the period of one at the most common
    // size, as the echo test takes it.
    private static int[] SizePattern(Dictionary<uint, byte[]> packets, long first)
    {
        for (var period = 1; period <= MaxPeriod; period++)
        {
            var pattern = new int[period];
            var fits = true;

            for (var phase = 0; phase < period && fits; phase++)
            {
                var sizes = packets
                    .Where(p => (p.Key - first) % period == phase)
                    .Select(p => p.Value.Length)
                    .ToList();
                if (sizes.Count == 0)
                {
                    fits = false;
                    break;
                }

                var (size, count) = MostCommon(sizes);
                pattern[phase] = size / 2 * 2;
                fits = count >= sizes.Count * 0.95 && pattern[phase] > 0;
            }

            if (fits)
                return pattern;
        }

        return [MostCommon(packets.Values.Select(p => p.Length).ToList()).Size / 2 * 2];
    }

    // The most common size; of sizes as common, the first seen.
    private static (int Size, int Count) MostCommon(List<int> sizes) =>
        sizes
            .GroupBy(size => size)
            .Select(group => (Size: group.Key, Count: group.Count()))
            .OrderByDescending(entry => entry.Count)
            .First();
}

/// <param name="Samples">The stream, mono 16-bit, zeros where a packet is missing.</param>
/// <param name="Datagrams">Every datagram added, a counter alone included.</param>
/// <param name="Packets">The datagrams that carried audio, duplicates included.</param>
/// <param name="PacketBytes">The payload sizes the packets repeat, from the first counter on.</param>
/// <param name="PayloadSizes">Each payload size seen, in bytes, and how many packets had it, duplicates included.</param>
/// <param name="OffPattern">The packets, duplicates not counted, whose payload is not their place's size in <paramref name="PacketBytes"/>.</param>
/// <param name="Missing">Packets missing between the first counter and the last.</param>
/// <param name="MissingSamples">The samples those packets would have carried.</param>
/// <param name="Restarts">How often the counter started over (<see cref="MicStreamAssembler.RestartThreshold"/>).</param>
public sealed record MicStream(
    short[] Samples,
    int Datagrams,
    int Packets,
    IReadOnlyList<int> PacketBytes,
    IReadOnlyDictionary<int, int> PayloadSizes,
    int OffPattern,
    long FirstCounter,
    long LastCounter,
    int Missing,
    long MissingSamples,
    int Duplicates,
    int Reordered,
    int Restarts
);
