using System.Buffers.Binary;

namespace IntercomServer.Tests;

/// <summary>
/// The occasional sound's level, on PCM made here: the whole gain to the loudness, at most
/// +30 dB, and a limiter that keeps every sample at −1 dBFS or below, bringing its gain down in a
/// straight line over the 5 ms ahead of a sample that needs it, to just what that sample needs,
/// and back up after it with a time constant of 100 ms. Where no sample needs it, the PCM is the
/// gain's alone, to the bit. The ambient sound's level is <c>AmbientPlayerTests</c>'.
/// </summary>
public sealed class LevellingTests
{
    private const int SampleRate = 16000;

    // −1 dBFS as a sample, rounded down.
    private const int Ceiling = 29204;

    // The look-ahead, 5 ms, in samples.
    private const int LookAhead = 80;

    [Fact]
    public void The_limiter_keeps_a_loud_peak_at_minus_1_dBFS_bringing_its_gain_down_in_a_line_ahead_of_it_and_back_up_after()
    {
        // A bed at 1000 with one sample at 20000, half a second in, at a gain of +25 dB: the bed
        // comes to about 17783, below the ceiling, and the peak to about 355656.
        const int at = SampleRate / 2;
        var pcm = Enumerable.Repeat((short)1000, 2 * SampleRate).ToArray();
        pcm[at] = 20000;
        var factor = Math.Pow(10, 25 / 20.0);
        var bed = 1000 * factor;
        var needed = Ceiling / (20000 * factor);

        var (limited, output) = Limit(pcm, loudness: -35, target: -10);

        Assert.Equal(25, limited.Gain, 9);
        Assert.Equal(20 * Math.Log10(1 / needed), limited.Reduction, 6);
        Assert.All(output, sample => Assert.InRange(Math.Abs((int)sample), 0, Ceiling));
        Assert.InRange(output[at], Ceiling - 1, Ceiling);
        // Ahead of the look-ahead, the gain's alone, to the bit.
        for (var i = 0; i <= at - LookAhead; i++)
            Assert.Equal((short)Math.Round(bed), output[i]);
        // Over it, the gain comes down in a straight line to what the peak needs.
        for (var k = 1; k < LookAhead; k++)
            Assert.InRange(output[at - LookAhead + k], bed * (1 - k * (1 - needed) / LookAhead) - 1, bed * (1 - k * (1 - needed) / LookAhead) + 1);
        // After it, the gain goes back up, step by step, still more than 1 dB down 50 ms on, and
        // within 0.1 dB half a second on.
        for (var i = at + 2; i < output.Length; i++)
            Assert.True(output[i] >= output[i - 1], $"Sample {i} is {output[i]}, below the {output[i - 1]} before it.");
        Assert.True(output[at + SampleRate / 20] < bed * Math.Pow(10, -1 / 20.0));
        Assert.True(output[at + SampleRate / 2] > bed * Math.Pow(10, -0.1 / 20.0));
    }

    [Fact]
    public void Loud_noise_is_kept_at_minus_1_dBFS_everywhere_and_nothing_clips()
    {
        var random = new Random(1);
        var pcm = Enumerable.Range(0, SampleRate).Select(_ => (short)random.Next(-32768, 32768)).ToArray();

        var (limited, output) = Limit(pcm, loudness: -10, target: -10 + 20);

        Assert.Equal(20, limited.Gain, 9);
        Assert.True(limited.Reduction > 20, $"The limiter took off {limited.Reduction:0.0} dB.");
        Assert.All(output, sample => Assert.InRange(Math.Abs((int)sample), 0, Ceiling));
        // The noise is still there, limited, not silenced.
        Assert.True(output.Count(sample => Math.Abs((int)sample) > Ceiling / 4) > output.Length / 4);
    }

    [Fact]
    public void A_sound_that_needs_no_limiting_is_the_gain_s_alone_to_the_bit()
    {
        var random = new Random(1);
        var pcm = Enumerable.Range(0, SampleRate).Select(_ => (short)random.Next(-10000, 10001)).ToArray();
        // +5 dB brings the peak to about 17783.
        var factor = Math.Pow(10, 5 / 20.0);
        var plain = pcm.Select(sample => (short)Math.Round(sample * factor)).ToArray();

        var (limited, output) = Limit(pcm, loudness: -20, target: -15);

        Assert.Equal(new Limited(5, 0), limited);
        Assert.Equal(plain, output);
    }

    [Fact]
    public void The_gain_is_at_most_30_dB_so_a_sound_too_quiet_to_measure_is_lifted_no_further_and_silence_stays_silent()
    {
        // About −80 dBFS: the meter reads its floor, −70 LUFS, 60 dB short of the target.
        var quiet = Enumerable.Range(0, SampleRate).Select(i => (short)(i % 2 == 0 ? 3 : -3)).ToArray();
        var (quietLimited, quietOutput) = Limit(quiet, loudness: -70, target: -10);
        var (silenceLimited, silenceOutput) = Limit(new short[SampleRate], loudness: -70, target: -10, peak: double.NegativeInfinity);

        Assert.Equal(new Limited(30, 0), quietLimited);
        Assert.All(quietOutput, sample => Assert.Equal(95, Math.Abs((int)sample)));
        Assert.Equal(new Limited(30, 0), silenceLimited);
        Assert.All(silenceOutput, sample => Assert.Equal(0, sample));
    }

    [Fact]
    public void The_ambient_sound_s_gain_is_at_most_30_dB_too()
    {
        var silence = Measured(new short[SampleRate], loudness: -70, peak: double.NegativeInfinity);

        Assert.Equal(30, Levelling.Apply(silence, -10));
    }

    // Levels pcm, measured at loudness, to target, and returns what the limiter did and the PCM.
    private static (Limited Limited, short[] Output) Limit(short[] pcm, double loudness, double target, double? peak = null)
    {
        var measured = Measured(pcm, loudness, peak ?? 20 * Math.Log10(pcm.Max(sample => Math.Abs((int)sample)) / 32768.0));
        var limited = Levelling.ApplyLimited(measured, target, SampleRate);
        var output = new short[pcm.Length];
        for (var i = 0; i < output.Length; i++)
            output[i] = BinaryPrimitives.ReadInt16LittleEndian(measured.Pcm.AsSpan(2 * i));
        return (limited, output);
    }

    private static MeasuredAudio Measured(short[] pcm, double loudness, double peak)
    {
        var bytes = new byte[pcm.Length * 2];
        for (var i = 0; i < pcm.Length; i++)
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(2 * i), pcm[i]);
        return new MeasuredAudio(bytes, loudness, peak);
    }
}
