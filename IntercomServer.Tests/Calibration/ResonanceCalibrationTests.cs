using IntercomServer.Utils.Audio.Calibration;

namespace IntercomServer.Tests.Calibration;

/// <summary>
/// Calibrate's sweeps and their analysis: the stream is a lead silence, then each log sweep at
/// its RMS level followed by its gap of silence. Played through a synthetic intercom — a case
/// resonance, a roll-off below it and a second peak above it, a delay, noise, a mild nonlinearity
/// and lost packets — its recording gives the resonance's frequency within a hertz, and a notch
/// fitted to the peak: a small resonance's own gain and Q, a big one's cut capped at 10 dB. A notch
/// that can flatten a lopsided peak keeps its fitted frequency; one capped at 10 dB sits on the
/// detected peak. A unit with no peak in the search band has its notch off. A recording of noise alone, one
/// too short, a clipping microphone, sweeps too quiet above the noise and sweeps that disagree on
/// the peak fail, with no notch.
/// </summary>
public sealed class ResonanceCalibrationTests
{
    private static readonly SweepPlan Plan = SweepPlan.Default;

    [Fact]
    public void The_stream_is_the_lead_silence_then_each_sweep_at_its_level_followed_by_its_gap()
    {
        var stream = ResonanceCalibration.BuildStream(Plan);

        var lead = (int)(Plan.LeadSeconds * Plan.SampleRate);
        var sweep = (int)(Plan.SweepSeconds * Plan.SampleRate);
        var gap = (int)(Plan.GapSeconds * Plan.SampleRate);
        Assert.Equal(lead + Plan.Sweeps * (sweep + gap), stream.Length);
        Assert.All(stream[..lead], s => Assert.Equal(0, s));
        var first = stream.AsSpan(lead, sweep);
        for (var k = 0; k < Plan.Sweeps; k++)
        {
            var start = lead + k * (sweep + gap);
            Assert.True(stream.AsSpan(start, sweep).SequenceEqual(first));
            Assert.All(stream[(start + sweep)..(start + sweep + gap)], s => Assert.Equal(0, s));
        }
        var rms = Math.Sqrt(first.ToArray().Average(s => (double)s * s)) / 32768;
        Assert.InRange(20 * Math.Log10(rms), Plan.LevelDbfs - 0.2, Plan.LevelDbfs + 0.1);
        Assert.Equal(stream, ResonanceCalibration.BuildStream(Plan));
    }

    [Fact]
    public void A_big_resonance_is_found_within_a_hertz_and_its_notch_capped_at_10_dB()
    {
        var intercom = new SyntheticIntercom { ResonanceHz = 237 };
        // Two packets lost in the second sweep, one where it passes the resonance.
        var lost = intercom.DelaySamples + Start(1);
        var recording = intercom.Record(
            ResonanceCalibration.BuildStream(Plan),
            lost + SweepTime(237) - 160,
            lost + (int)(3.0 * Plan.SampleRate)
        );

        var result = ResonanceCalibration.Analyze(Plan, recording);

        Assert.Null(result.Error);
        Assert.Null(result.Failure);
        Assert.InRange(result.FrequencyHz!.Value, 236, 238);
        Assert.Equal(Plan.Sweeps, result.RunFrequenciesHz.Count);
        Assert.All(result.RunFrequenciesHz, f => Assert.InRange(f, 236, 238));
        Assert.InRange(result.SpreadHz, 0, 1);
        Assert.InRange(result.DelayMs, 1299, 1301);
        Assert.True(result.SnrDb > 30, $"SNR {result.SnrDb:0.0} dB");
        Assert.True(result.ProminenceDb > 15, $"prominence {result.ProminenceDb:0.0} dB");
        Assert.Contains(result.Warnings, w => w.StartsWith("2 lost packets"));
        AssertPlot(result);
        var peak = IndexOfMax(result.ResponseDb);
        Assert.InRange(result.FrequenciesHz[peak], 233, 241);

        Assert.Equal(Math.Round(result.FrequencyHz!.Value), result.NotchHz);
        Assert.Equal(-10, result.NotchDb);
        Assert.InRange(result.NotchQ!.Value, 1, 30);
        Assert.Equal(300, result.CorrectedResponseDb.Count);
        Assert.InRange(result.ResponseDb[peak] - result.CorrectedResponseDb[peak], 9, 10);
    }

    [Fact]
    public void A_small_resonance_gets_a_notch_of_its_own_gain_and_Q()
    {
        // Without the second peak: its skirt would hold this one's prominence near 6 dB, where
        // the notch is off.
        var intercom = new SyntheticIntercom
        {
            ResonanceHz = 237,
            ResonanceDb = 8,
            ResonanceQ = 8,
            SecondPeak = false,
        };

        var result = ResonanceCalibration.Analyze(Plan, intercom.Record(ResonanceCalibration.BuildStream(Plan)));

        Assert.Null(result.Failure);
        Assert.InRange(result.FrequencyHz!.Value, 236, 238);
        Assert.InRange(result.NotchHz!.Value, 236, 238);
        Assert.InRange(result.NotchDb!.Value, -9, -7);
        Assert.InRange(result.NotchQ!.Value, 7, 9);
        // The notch flattens the peak: what is left of it around 237 Hz is flat within a decibel
        // or so.
        var around = Enumerable
            .Range(0, result.FrequenciesHz.Count)
            .Where(j => result.FrequenciesHz[j] is >= 215 and <= 260)
            .Select(j => result.CorrectedResponseDb[j])
            .ToArray();
        Assert.InRange(around.Max() - around.Min(), 0, 1.5);
    }

    [Fact]
    public void A_notch_that_can_flatten_a_lopsided_peak_keeps_the_frequency_it_is_fitted_to()
    {
        // The shoulder below the resonance draws the fitted notch about 2 Hz under the peak.
        var intercom = new SyntheticIntercom
        {
            ResonanceHz = 237,
            ResonanceDb = 8,
            ResonanceQ = 8,
            SecondPeak = false,
            ShoulderDb = 3,
        };

        var result = ResonanceCalibration.Analyze(Plan, intercom.Record(ResonanceCalibration.BuildStream(Plan)));

        Assert.Null(result.Failure);
        Assert.True(result.NotchDb > -10, $"notch {result.NotchDb} dB");
        Assert.NotEqual(Math.Round(result.FrequencyHz!.Value), result.NotchHz);
        Assert.InRange(result.NotchHz!.Value, result.FrequencyHz.Value * 0.95, result.FrequencyHz.Value * 1.05);
    }

    [Fact]
    public void A_notch_capped_at_10_dB_sits_on_the_detected_peak()
    {
        // The same lopsided peak, too tall to flatten: fitted freely, the notch would sit about
        // 2 Hz under it.
        var intercom = new SyntheticIntercom
        {
            ResonanceHz = 237,
            ResonanceDb = 20,
            ResonanceQ = 8,
            SecondPeak = false,
            ShoulderDb = 10,
        };

        var result = ResonanceCalibration.Analyze(Plan, intercom.Record(ResonanceCalibration.BuildStream(Plan)));

        Assert.Null(result.Failure);
        Assert.Equal(-10, result.NotchDb);
        Assert.Equal(Math.Round(result.FrequencyHz!.Value), result.NotchHz);
    }

    [Fact]
    public void A_unit_with_no_peak_in_the_band_has_its_notch_off()
    {
        var intercom = new SyntheticIntercom { ResonanceHz = null };

        var result = ResonanceCalibration.Analyze(Plan, intercom.Record(ResonanceCalibration.BuildStream(Plan)));

        Assert.Null(result.Failure);
        Assert.Null(result.Error);
        Assert.Null(result.FrequencyHz);
        Assert.True(result.ProminenceDb < 6, $"prominence {result.ProminenceDb:0.0} dB");
        Assert.Equal(Plan.Sweeps, result.RunFrequenciesHz.Count);
        Assert.Null(result.NotchHz);
        Assert.Equal(0, result.NotchDb);
        Assert.Null(result.NotchQ);
        AssertPlot(result);
        Assert.Equal(result.ResponseDb, result.CorrectedResponseDb);
    }

    [Fact]
    public void A_recording_of_noise_alone_finds_no_stream()
    {
        var intercom = new SyntheticIntercom { GainDb = double.NegativeInfinity };

        var result = ResonanceCalibration.Analyze(Plan, intercom.Record(ResonanceCalibration.BuildStream(Plan)));

        AssertFailed(ResonanceFailure.NoStream, result);
        Assert.Empty(result.FrequenciesHz);
        Assert.Empty(result.ResponseDb);
        Assert.Empty(result.RunResponsesDb);
    }

    [Fact]
    public void A_recording_that_stops_before_the_last_sweep_has_ended_is_too_short()
    {
        var intercom = new SyntheticIntercom { ResonanceHz = 237 };
        var recording = intercom.Record(ResonanceCalibration.BuildStream(Plan));

        var result = ResonanceCalibration.Analyze(Plan, recording.AsSpan(0, recording.Length - 4 * Plan.SampleRate));

        AssertFailed(ResonanceFailure.TooShort, result);
        Assert.InRange(result.DelayMs, 1299, 1301);
    }

    [Fact]
    public void A_microphone_that_clips_fails_the_measurement()
    {
        var intercom = new SyntheticIntercom { ResonanceHz = 237, GainDb = 14 };

        var result = ResonanceCalibration.Analyze(Plan, intercom.Record(ResonanceCalibration.BuildStream(Plan)));

        AssertFailed(ResonanceFailure.Clipped, result);
        AssertPlot(result);
    }

    [Fact]
    public void Sweeps_too_quiet_above_the_noise_fail_on_their_SNR()
    {
        var intercom = new SyntheticIntercom { ResonanceHz = 237, GainDb = -40 };

        var result = ResonanceCalibration.Analyze(Plan, intercom.Record(ResonanceCalibration.BuildStream(Plan)));

        AssertFailed(ResonanceFailure.LowSnr, result);
        Assert.True(result.SnrDb < 15, $"SNR {result.SnrDb:0.0} dB");
        Assert.InRange(result.DelayMs, 1299, 1301);
        AssertPlot(result);
    }

    [Fact]
    public void Sweeps_that_disagree_on_the_peak_fail_on_their_spread()
    {
        var intercom = new SyntheticIntercom { ResonanceHzBySweep = [237, 237, 247] };

        var result = ResonanceCalibration.Analyze(Plan, intercom.Record(ResonanceCalibration.BuildStream(Plan)));

        AssertFailed(ResonanceFailure.Spread, result);
        Assert.InRange(result.SpreadHz, 9, 11);
        AssertPlot(result);
    }

    private static void AssertFailed(ResonanceFailure failure, ResonanceResult result)
    {
        Assert.Equal(failure, result.Failure);
        Assert.False(string.IsNullOrEmpty(result.Error));
        Assert.Null(result.FrequencyHz);
        Assert.Null(result.NotchHz);
        Assert.Null(result.NotchDb);
        Assert.Null(result.NotchQ);
        Assert.Empty(result.CorrectedResponseDb);
    }

    private static void AssertPlot(ResonanceResult result)
    {
        Assert.Equal(300, result.FrequenciesHz.Count);
        Assert.InRange(result.FrequenciesHz[0], Plan.StartHz * 1.1 - 0.01, Plan.StartHz * 1.1 + 0.01);
        Assert.InRange(result.FrequenciesHz[^1], Plan.EndHz * 0.95 - 0.01, Plan.EndHz * 0.95 + 0.01);
        Assert.Equal(300, result.ResponseDb.Count);
        Assert.Equal(Plan.Sweeps, result.RunResponsesDb.Count);
        Assert.All(result.RunResponsesDb, r => Assert.Equal(300, r.Count));
        var sorted = result.ResponseDb.Order().ToArray();
        Assert.InRange((sorted[149] + sorted[150]) / 2, -1e-9, 1e-9);
    }

    private static int Start(int sweep) =>
        (int)((Plan.LeadSeconds + sweep * (Plan.SweepSeconds + Plan.GapSeconds)) * Plan.SampleRate);

    // When the sweep passes f, in samples from its start.
    private static int SweepTime(double f) =>
        (int)(Plan.SweepSeconds / Math.Log(Plan.EndHz / Plan.StartHz) * Math.Log(f / Plan.StartHz) * Plan.SampleRate);

    private static int IndexOfMax(IReadOnlyList<double> values)
    {
        var best = 0;
        for (var i = 1; i < values.Count; i++)
        {
            if (values[i] > values[best])
            {
                best = i;
            }
        }
        return best;
    }
}

/// <summary>
/// An intercom's speaker and microphone, simulated: the stream played at a gain, the speaker's
/// roll-off below 150 Hz, the case resonance (by default +20 dB at Q 16; a resonance by sweep
/// changes between sweeps, in their gaps), a second peak at 420 Hz unless it is left out, a broad
/// shoulder at 215 Hz where one is asked for, the microphone's mild compression (a small cubic
/// term), 1.3 s of delay, white noise at -70 dBFS, int16, and a 20 ms run of zeros for each lost
/// packet.
/// </summary>
file sealed class SyntheticIntercom
{
    private const int Rate = 16000;

    public double? ResonanceHz { get; init; }

    public double[]? ResonanceHzBySweep { get; init; }

    public double ResonanceDb { get; init; } = 20;

    public double ResonanceQ { get; init; } = 16;

    public bool SecondPeak { get; init; } = true;

    public double ShoulderDb { get; init; }

    public double GainDb { get; init; }

    public int DelaySamples { get; } = (int)(1.3 * Rate);

    public short[] Record(short[] stream, params int[] lostPackets)
    {
        var gain = Math.Pow(10, GainDb / 20);
        var signal = stream.Select(s => s / 32768.0 * gain).ToArray();
        Biquad.HighPass(150, 0.7).Apply(signal);
        if (ResonanceHz is { } resonance)
        {
            Biquad.Peak(resonance, ResonanceDb, ResonanceQ).Apply(signal);
        }
        if (ResonanceHzBySweep is { } bySweep)
        {
            var plan = SweepPlan.Default;
            var period = (int)((plan.SweepSeconds + plan.GapSeconds) * Rate);
            // From the middle of the gap before each sweep to the middle of the gap after it.
            var from = 0;
            for (var k = 0; k < bySweep.Length; k++)
            {
                var to = k == bySweep.Length - 1
                    ? signal.Length
                    : (int)((plan.LeadSeconds + plan.SweepSeconds + plan.GapSeconds / 2) * Rate) + k * period;
                Biquad.Peak(bySweep[k], ResonanceDb, ResonanceQ).Apply(signal.AsSpan(from, to - from));
                from = to;
            }
        }
        if (SecondPeak)
        {
            Biquad.Peak(420, 10, 4).Apply(signal);
        }
        if (ShoulderDb != 0)
        {
            Biquad.Peak(215, ShoulderDb, 3).Apply(signal);
        }

        var random = new Random(1234);
        var noise = 32768 * Math.Pow(10, -70 / 20.0);
        var recording = new short[DelaySamples + signal.Length + 2 * Rate];
        for (var i = 0; i < recording.Length; i++)
        {
            var j = i - DelaySamples;
            var v = j >= 0 && j < signal.Length ? signal[j] : 0;
            v -= 0.1 * v * v * v;
            var s = v * 32768 + noise * Gaussian(random);
            recording[i] = (short)Math.Clamp(Math.Round(s), short.MinValue, short.MaxValue);
        }
        foreach (var start in lostPackets)
        {
            Array.Clear(recording, start, Rate / 50);
        }
        return recording;
    }

    private static double Gaussian(Random random) =>
        Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());

    /// <summary>The RBJ cookbook's biquads, at 16 kHz.</summary>
    private sealed class Biquad(double b0, double b1, double b2, double a0, double a1, double a2)
    {
        public static Biquad Peak(double f, double db, double q)
        {
            var a = Math.Pow(10, db / 40);
            var w = 2 * Math.PI * f / Rate;
            var alpha = Math.Sin(w) / (2 * q);
            return new Biquad(1 + alpha * a, -2 * Math.Cos(w), 1 - alpha * a, 1 + alpha / a, -2 * Math.Cos(w), 1 - alpha / a);
        }

        public static Biquad HighPass(double f, double q)
        {
            var w = 2 * Math.PI * f / Rate;
            var alpha = Math.Sin(w) / (2 * q);
            var c = Math.Cos(w);
            return new Biquad((1 + c) / 2, -(1 + c), (1 + c) / 2, 1 + alpha, -2 * c, 1 - alpha);
        }

        public void Apply(Span<double> x)
        {
            double x1 = 0, x2 = 0, y1 = 0, y2 = 0;
            for (var i = 0; i < x.Length; i++)
            {
                var y = (b0 * x[i] + b1 * x1 + b2 * x2 - a1 * y1 - a2 * y2) / a0;
                x2 = x1;
                x1 = x[i];
                y2 = y1;
                y1 = y;
                x[i] = y;
            }
        }
    }
}
