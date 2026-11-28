using System.Buffers.Binary;

namespace IntercomServer.ChatGpt.Audio;

/// <summary>
/// The microphone's noise gate, which keeps the device's echo of the model's own voice out of the
/// model's input. It works on mono 16-bit PCM at the microphone's own rate and hands on exactly
/// as many bytes as each packet brings, so the model's input runs on without a break: the
/// microphone's audio while the gate is open, silence while it is closed.
///
/// It opens on a packet whose RMS reaches the threshold once the run of such packets has lasted
/// the attack time, so a brief echo transient does not open it. It closes on a packet below the
/// threshold once the run of those has lasted the hold time; that packet still passes. What it
/// hands on runs the attack time plus the pre-roll behind what it takes, and an opening passes
/// all of that delayed audio as well: the speech's onset and the run-up before it reach the model
/// in their place in the stream. A threshold of zero or below turns the gate off: each packet is
/// handed on as it came, with no delay.
///
/// Not thread-safe: an instance is driven from a single thread.
/// </summary>
internal sealed class MicrophoneGate
{
    private readonly double _threshold;
    private readonly long _attackSamples;
    private readonly long _holdSamples;

    // What the gate has taken and not yet handed on, oldest first. Between two packets it holds
    // exactly the attack time plus the pre-roll.
    private readonly Queue<Chunk> _delayed = new();

    private long _loudSamples;
    private long _quietSamples;

    public MicrophoneGate(int sampleRate, double threshold, int attackMs, int holdMs, int prerollMs)
    {
        _threshold = threshold;
        _attackSamples = (long)attackMs * sampleRate / 1000;
        _holdSamples = (long)holdMs * sampleRate / 1000;

        if (IsEnabled)
            _delayed.Enqueue(new Chunk(new byte[(long)(attackMs + prerollMs) * sampleRate / 1000 * 2]));
    }

    public double Threshold => _threshold;

    public bool IsEnabled => _threshold > 0;

    public bool IsOpen { get; private set; }

    /// <summary>
    /// Takes one packet of the microphone, whole 16-bit samples, and returns as many bytes of the
    /// model's input.
    /// </summary>
    public byte[] Process(ReadOnlySpan<byte> pcm)
    {
        if (!IsEnabled)
            return pcm.ToArray();

        var samples = pcm.Length / 2;
        var loud = Rms(pcm) >= _threshold;
        if (loud)
        {
            _loudSamples += samples;
            _quietSamples = 0;
        }
        else
        {
            _quietSamples += samples;
            _loudSamples = 0;
        }

        var chunk = new Chunk(pcm.ToArray());
        if (IsOpen)
        {
            chunk.Passes = true;
            if (!loud && _quietSamples >= _holdSamples)
                IsOpen = false;
        }
        else if (loud && _loudSamples >= _attackSamples)
        {
            IsOpen = true;
            chunk.Passes = true;
            foreach (var delayed in _delayed)
                delayed.Passes = true;
        }

        _delayed.Enqueue(chunk);
        return HandOn(pcm.Length);
    }

    /// <summary>The RMS amplitude of mono 16-bit little-endian PCM, from 0 to 32768.</summary>
    public static double Rms(ReadOnlySpan<byte> pcm)
    {
        var samples = pcm.Length / 2;
        long sumSquares = 0;
        for (var i = 0; i < samples; i++)
        {
            long sample = BinaryPrimitives.ReadInt16LittleEndian(pcm[(i * 2)..]);
            sumSquares += sample * sample;
        }

        return Math.Sqrt((double)sumSquares / samples);
    }

    private byte[] HandOn(int length)
    {
        var output = new byte[length];
        var written = 0;
        while (written < length)
        {
            var front = _delayed.Peek();
            var take = Math.Min(length - written, front.Data.Length - front.Offset);
            if (front.Passes)
                Buffer.BlockCopy(front.Data, front.Offset, output, written, take);

            front.Offset += take;
            written += take;
            if (front.Offset == front.Data.Length)
                _delayed.Dequeue();
        }

        return output;
    }

    private sealed class Chunk(byte[] data)
    {
        public byte[] Data { get; } = data;

        public int Offset { get; set; }

        public bool Passes { get; set; }
    }
}
