using System.Buffers.Binary;

namespace IntercomServer;

/// <summary>
/// The level the ambient and the occasional sound play at: a track's integrated loudness brought
/// to a target by a gain of at most <see cref="MaxGain"/>, with its sample peak kept at −1 dBFS or
/// below. The ambient sound holds its gain down to keep its peak there (<see cref="Apply"/>). The
/// occasional sound takes the whole gain, and a look-ahead limiter keeps its peaks there
/// (<see cref="ApplyLimited"/>), so a track whose peaks stand far above its loudness, as a short,
/// sharp sound's do, plays as loud as the rest.
/// </summary>
internal static class Levelling
{
    /// <summary>
    /// The most gain a track is given, in dB. Silence, and a track too quiet for the meter, measure
    /// at its floor, −70 LUFS, and would otherwise be lifted by all the way from there.
    /// </summary>
    public const double MaxGain = 30;

    // The level, in dBFS, a track's peak is kept at.
    private const double PeakCeiling = -1;

    // FFmpeg prints a level to a tenth of a dB, so a track's own peak lies up to this far above
    // the one its meter gives.
    private const double PeakRounding = 0.05;

    // The ceiling as a sample, rounded down, so a sample the limiter rounds stays at or below it.
    private static readonly double CeilingSample = Math.Floor(32768 * Math.Pow(10, PeakCeiling / 20));

    /// <summary>The limiter's look-ahead: its gain comes down over this time ahead of a peak.</summary>
    public static readonly TimeSpan LookAhead = TimeSpan.FromMilliseconds(5);

    /// <summary>The time constant the limiter's gain goes back up with after a peak.</summary>
    public static readonly TimeSpan Release = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Applies to the 16-bit PCM of <paramref name="measured"/>, in place, the gain that brings its
    /// integrated loudness to <paramref name="loudness"/> LUFS, at most <see cref="MaxGain"/>, held
    /// down so that its sample peak stays at −1 dBFS or below, and returns that gain in dB.
    /// </summary>
    public static double Apply(MeasuredAudio measured, double loudness)
    {
        // Silence measures a peak of negative infinity, so its gain is the loudness's alone.
        var gain = Math.Min(Gain(measured, loudness), PeakCeiling - (measured.Peak + PeakRounding));
        var factor = Factor(gain);
        var pcm = measured.Pcm;
        for (var i = 0; i < pcm.Length; i += 2)
            Write(pcm, i, Read(pcm, i) * factor);

        return gain;
    }

    /// <summary>
    /// Applies to the mono 16-bit PCM of <paramref name="measured"/>, at
    /// <paramref name="sampleRate"/>, in place, the gain that brings its integrated loudness to
    /// <paramref name="loudness"/> LUFS, at most <see cref="MaxGain"/>, and a limiter that keeps
    /// every sample at −1 dBFS or below. The limiter's gain comes down smoothly over
    /// <see cref="LookAhead"/> ahead of a sample that would pass −1 dBFS, to just what it needs
    /// there, and goes back up with the time constant <see cref="Release"/>. Where no sample needs
    /// it, the PCM is the gain's alone, to the bit.
    /// </summary>
    public static Limited ApplyLimited(MeasuredAudio measured, double loudness, int sampleRate)
    {
        var gain = Gain(measured, loudness);
        var factor = Factor(gain);
        var pcm = measured.Pcm;
        var samples = pcm.Length / 2;
        var window = Math.Max(1, (int)Math.Round(sampleRate * LookAhead.TotalSeconds));
        var recovery = Math.Exp(-1 / (sampleRate * Release.TotalSeconds));

        // Three stages, a window apart. The envelope is the gain each sample needs to stay at the
        // ceiling, released back toward 1 no faster than the release time allows. The hold is the
        // envelope's least over the window from a sample on, kept as a queue of its candidates,
        // ascending. A sample is scaled by the mean of the holds over the window up to it, each of
        // which takes in the sample itself, so the mean is at most what the sample needs, and it
        // ramps down over the window ahead of a peak. Step i takes in sample i's envelope and
        // gives out sample i - window + 1; past the last sample, nothing needs limiting.
        var envelope = 1.0;
        var candidates = new (int Index, double Value)[window];
        var first = 0;
        var count = 0;
        var holds = new double[window];
        var sum = 0.0;
        var least = 1.0;
        for (var i = 0; i < samples + window - 1; i++)
        {
            var needed = i < samples ? Needed(Read(pcm, 2 * i) * factor) : 1;
            envelope = Math.Min(needed, 1 - (1 - envelope) * recovery);

            if (count > 0 && candidates[first].Index <= i - window)
            {
                first = (first + 1) % window;
                count--;
            }
            while (count > 0 && candidates[(first + count - 1) % window].Value >= envelope)
                count--;
            candidates[(first + count) % window] = (i, envelope);
            count++;

            // The hold of the window from sample i - window + 1 on, which takes the place of the
            // one a window before it in the mean. Before the first sample, no hold left the mean.
            var at = i - window + 1;
            var slot = (at + window) % window;
            sum += candidates[first].Value - holds[slot];
            holds[slot] = candidates[first].Value;
            if (at < 0)
                continue;

            var scale = Math.Min(1, sum / window);
            least = Math.Min(least, scale);
            Write(pcm, 2 * at, Read(pcm, 2 * at) * factor * scale);
        }

        return new Limited(gain, 20 * Math.Log10(1 / least));
    }

    // The gain that brings the loudness to the target, at most MaxGain.
    private static double Gain(MeasuredAudio measured, double loudness) => Math.Min(loudness - measured.Loudness, MaxGain);

    private static double Factor(double gain) => Math.Pow(10, gain / 20);

    // The gain a sample of the level given needs to stay at the ceiling.
    private static double Needed(double sample) => Math.Abs(sample) > CeilingSample ? CeilingSample / Math.Abs(sample) : 1;

    private static short Read(byte[] pcm, int offset) => BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(offset));

    private static void Write(byte[] pcm, int offset, double sample) =>
        BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(offset), (short)Math.Round(sample));
}

/// <summary>
/// What <see cref="Levelling.ApplyLimited"/> did: the gain it applied, and the most the limiter
/// took off it at any sample, both in dB.
/// </summary>
internal readonly record struct Limited(double Gain, double Reduction);
