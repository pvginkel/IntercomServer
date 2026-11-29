using System.Globalization;
using static System.FormattableString;

namespace IntercomServer.Utils.Audio.Calibration;

/// <summary>
/// Calibrate's measurement of an intercom's case resonance (firmware audio plan W11.3): the stream
/// of log sweeps the bench plays through the intercom's speaker, and the analysis of its raw
/// microphone's recording of them, which finds the resonance's frequency for the playback notch.
/// </summary>
public static class ResonanceCalibration
{
    // The SNR: each sweep's mean power between StartHz and EndHz (a Hann periodogram of its span
    // of the recording, its mean removed) over the lead silence's, in dB, the weakest sweep's.
    // Below this the measurement fails; the bench intercom gives about 30 dB at -30 dBFS.
    internal const double MinSnrDb = 15;

    // The mean response's peak in the search band must stand this far above the higher of the
    // lowest points either side of it in the band (SweepResponse.Prominence), or the notch is
    // proposed off. intercom_6's stands about 20 dB; one of 6 dB is no case resonance to cut.
    internal const double MinProminenceDb = 6;

    internal const double MaxSpreadHz = 5;

    // More than this share of the stream's samples at full scale fails the measurement.
    internal const double MaxClippedFraction = 0.0005;

    // The whole-stream match's peak over the median of its magnitude (Locate), below which no
    // stream was found. White noise alone gives about 9; sweeps 12 dB above it, about 700.
    internal const double MinStreamRatio = 30;

    internal const int GridPoints = 300;

    // Each sweep is analysed from this long before it to this long after it.
    private const double PreSeconds = 0.25;
    private const double TailSeconds = 0.5;

    // The noise floor is measured over the lead silence less this much at either end.
    private const double LeadMarginSeconds = 0.02;

    // A lost packet arrives as a run of zeros; a run this long is not the microphone's.
    private const int DropoutMinSamples = 8;

    /// <summary>Lead silence, then each sweep followed by its gap. Deterministic.</summary>
    public static short[] BuildStream(SweepPlan plan)
    {
        var layout = SweepLayout.Of(plan);
        var sweep = Sweep(plan, layout);
        var stream = new short[layout.StreamLength(plan.Sweeps)];
        for (var k = 0; k < plan.Sweeps; k++)
        {
            sweep.CopyTo(stream, layout.SweepStart(k));
        }
        return stream;
    }

    /// <summary>
    /// Finds the case resonance in <paramref name="recorded"/>, the raw microphone's recording of
    /// <see cref="BuildStream"/>'s stream, between <paramref name="searchLowHz"/> and
    /// <paramref name="searchHighHz"/>.
    /// </summary>
    public static ResonanceResult Analyze(
        SweepPlan plan,
        ReadOnlySpan<short> recorded,
        double searchLowHz = 150,
        double searchHighHz = 350
    )
    {
        var layout = SweepLayout.Of(plan);
        double rate = plan.SampleRate;
        var passLow = plan.StartHz * 1.1;
        var passHigh = plan.EndHz * 0.95;
        if (!(searchLowHz >= passLow && searchHighHz <= passHigh && searchLowHz < searchHighHz))
        {
            throw new ArgumentOutOfRangeException(
                nameof(searchLowHz),
                Invariant($"The search band lies within the sweep's {passLow:0}-{passHigh:0} Hz.")
            );
        }

        var analysis = new Analysis(plan, layout, searchLowHz, searchHighHz);
        return analysis.Run(recorded);
    }

    internal static short[] Sweep(SweepPlan plan, SweepLayout layout)
    {
        var n = layout.SweepLength;
        double rate = plan.SampleRate;
        var seconds = n / rate;
        var k = Math.Log(plan.EndHz / plan.StartHz);
        var sweep = new short[n];
        for (var i = 0; i < n; i++)
        {
            var t = i / rate;
            var phase = 2 * Math.PI * plan.StartHz * seconds / k * (Math.Exp(t * k / seconds) - 1);
            var fade = 1.0;
            var fromEnd = n - 1 - i;
            if (i < layout.Fade)
            {
                fade = 0.5 - 0.5 * Math.Cos(Math.PI * i / layout.Fade);
            }
            else if (fromEnd < layout.Fade)
            {
                fade = 0.5 - 0.5 * Math.Cos(Math.PI * fromEnd / layout.Fade);
            }
            var s = Math.Round(layout.Amplitude * fade * Math.Sin(phase));
            sweep[i] = (short)Math.Clamp(s, short.MinValue, short.MaxValue);
        }
        return sweep;
    }

    private sealed class Analysis(SweepPlan plan, SweepLayout layout, double searchLow, double searchHigh)
    {
        private readonly double _rate = plan.SampleRate;
        private readonly double _passLow = plan.StartHz * 1.1;
        private readonly double _passHigh = plan.EndHz * 0.95;
        private readonly List<string> _warnings = [];
        private double _delayMs;

        public ResonanceResult Run(ReadOnlySpan<short> recorded)
        {
            var rec = new double[recorded.Length];
            for (var i = 0; i < rec.Length; i++)
            {
                rec[i] = recorded[i];
            }
            var sweep = Array.ConvertAll(Sweep(plan, layout), s => (double)s);
            var pre = Math.Min(layout.Lead, (int)Math.Round(PreSeconds * _rate));
            var tail = (int)Math.Round(TailSeconds * _rate);
            var streamLength = layout.StreamLength(plan.Sweeps);
            // Where the last sweep's response ends, from the stream's start.
            var lastEnd = layout.SweepStart(plan.Sweeps - 1) + layout.SweepLength + tail;

            // The stream may start anywhere the first sweep's response still fits.
            var maxLag = rec.Length - (layout.Lead + layout.SweepLength + tail);
            if (maxLag < 0)
            {
                return Fail(
                    ResonanceFailure.TooShort,
                    $"The recording lasts {Seconds(rec.Length)} s, too short for the sweeps, which need "
                        + $"{Seconds(lastEnd)} s."
                );
            }

            var (lag, ratio) = Locate(rec, sweep, maxLag);
            if (!(ratio >= MinStreamRatio))
            {
                return Fail(
                    ResonanceFailure.NoStream,
                    "No sweep was found in the microphone's recording: check that the intercom plays it and "
                        + "its microphone is on."
                );
            }
            _delayMs = lag * 1000 / _rate;
            if (lag + lastEnd > rec.Length)
            {
                return Fail(
                    ResonanceFailure.TooShort,
                    $"The recording stops {Seconds(lag + lastEnd - rec.Length)} s before the last sweep's "
                        + "response ends: record for longer."
                );
            }

            // Clipping, over the stream as recorded.
            var clipped = 0;
            var spanEnd = Math.Min(rec.Length, lag + streamLength);
            for (var i = lag; i < spanEnd; i++)
            {
                if (Math.Abs(rec[i]) >= short.MaxValue)
                {
                    clipped++;
                }
            }
            var clippedFraction = (double)clipped / Math.Max(1, spanEnd - lag);
            if (clipped > 0 && clippedFraction <= MaxClippedFraction)
            {
                _warnings.Add(Invariant($"The microphone clipped on {clipped} samples, too few to spoil the measurement."));
            }

            // The SNR (MinSnrDb).
            var margin = (int)Math.Round(LeadMarginSeconds * _rate);
            var noise = SweepResponse.BandPower(
                rec.AsSpan(lag + margin, layout.Lead - 2 * margin),
                _rate,
                plan.StartHz,
                plan.EndHz
            );
            var snr = double.MaxValue;
            for (var k = 0; k < plan.Sweeps; k++)
            {
                var signal = SweepResponse.BandPower(
                    rec.AsSpan(lag + layout.SweepStart(k), layout.SweepLength),
                    _rate,
                    plan.StartHz,
                    plan.EndHz
                );
                snr = Math.Min(snr, SweepResponse.Db(signal) - SweepResponse.Db(Math.Max(noise, 1e-6)));
            }

            // Each sweep's stretch of the recording, its lost packets filled in from the others.
            var segment = pre + layout.SweepLength + tail;
            var sent = new double[segment];
            sweep.CopyTo(sent, pre);
            var runs = new double[plan.Sweeps][];
            for (var k = 0; k < plan.Sweeps; k++)
            {
                runs[k] = rec.AsSpan(lag + layout.SweepStart(k) - pre, segment).ToArray();
            }
            FillDropouts(runs);

            var responses = runs.Select(y =>
                    SweepResponse.Measure(sent, y, _rate, _passLow, _passHigh, searchLow, searchHigh)
                )
                .ToArray();
            var binHz = responses[0].BinHz;
            var mean = new double[responses[0].Power.Length];
            foreach (var response in responses)
            {
                for (var i = 0; i < mean.Length; i++)
                {
                    mean[i] += response.Power[i] / responses.Length;
                }
            }

            // The plot: the mean and each run on a log grid, in dB, the mean's median at 0 dB.
            var grid = Grid();
            var meanDb = SweepResponse.OnGrid(mean, binHz, grid).Select(SweepResponse.Db).ToArray();
            var offset = Median(meanDb);
            var responseDb = meanDb.Select(d => d - offset).ToArray();
            var runResponsesDb = responses
                .Select(r =>
                    (IReadOnlyList<double>)
                        SweepResponse.OnGrid(r.Power, binHz, grid).Select(p => SweepResponse.Db(p) - offset).ToArray()
                )
                .ToArray();

            var frequencies = responses.Select(r => r.FrequencyHz).ToArray();
            var spread = frequencies.Max() - frequencies.Min();
            var prominence = SweepResponse.Prominence(mean, binHz, searchLow, searchHigh);

            ResonanceResult Result(
                double? frequency,
                ResonanceFailure? failure,
                string? error,
                Notch? notch = null
            ) =>
                new ResonanceResult(
                    frequency,
                    error,
                    frequencies,
                    spread,
                    prominence,
                    snr,
                    _delayMs,
                    searchLow,
                    searchHigh,
                    grid,
                    responseDb,
                    runResponsesDb
                )
                {
                    Failure = failure,
                    Warnings = _warnings.ToArray(),
                    NotchHz = notch is { GainDb: < 0 } on ? on.FrequencyHz : null,
                    NotchDb = notch?.GainDb,
                    NotchQ = notch is { GainDb: < 0 } q ? q.Q : null,
                    CorrectedResponseDb = notch is { } n
                        ? responseDb.Select((d, j) => d + n.FirmwareDb(_rate, grid[j])).ToArray()
                        : [],
                };

            if (clippedFraction > MaxClippedFraction)
            {
                return Result(
                    null,
                    ResonanceFailure.Clipped,
                    Invariant(
                        $"The microphone clipped on {clipped} samples ({clippedFraction * 100:0.00}% of the recording): lower the volume and calibrate again."
                    )
                );
            }
            if (snr < MinSnrDb)
            {
                return Result(
                    null,
                    ResonanceFailure.LowSnr,
                    Invariant(
                        $"The sweeps are only {snr:0} dB above the microphone's noise, and calibration needs {MinSnrDb:0} dB: raise the volume or quiet the room."
                    )
                );
            }
            // No peak stands out: the notch is off, and the runs have no peak to agree on.
            if (prominence < MinProminenceDb)
            {
                return Result(null, null, null, new Notch(0, 0, 0));
            }
            if (spread > MaxSpreadHz)
            {
                var list = string.Join(", ", frequencies.Select(f => f.ToString("0.0", CultureInfo.InvariantCulture)));
                return Result(
                    null,
                    ResonanceFailure.Spread,
                    Invariant(
                        $"The sweeps put the resonance {spread:0.0} Hz apart ({list} Hz), more than {MaxSpreadHz:0} Hz: calibrate again in a quiet room."
                    )
                );
            }
            var frequency = Median(frequencies);
            var proposal = NotchFit.Fit(mean, binHz, _rate, searchLow, searchHigh, frequency);
            if (proposal.GainDb <= -NotchFit.MaxCutDb)
            {
                _warnings.Add(
                    Invariant(
                        $"The resonance rises {prominence:0} dB above its surroundings, and the notch cuts {NotchFit.MaxCutDb:0} dB of it at most."
                    )
                );
            }
            return Result(frequency, null, null, proposal);
        }

        /// <summary>
        /// Where the stream starts in the recording, and how far the match stands out. The
        /// recording is deconvolved by one sweep, which puts a copy of the impulse response where
        /// each sweep's response starts; the stream's sweeps are then summed at their offsets, so
        /// the sum peaks where all of them line up, the response's peak (the polarity aside).
        /// </summary>
        private (int Lag, double Ratio) Locate(double[] rec, double[] sweep, int maxLag)
        {
            var n = Fft.NextPowerOfTwo(rec.Length + sweep.Length);
            var g = SweepResponse.Deconvolve(sweep, rec, n, _rate, _passLow, _passHigh);
            var z = new double[maxLag + 1];
            for (var lag = 0; lag <= maxLag; lag++)
            {
                var sum = 0.0;
                for (var k = 0; k < plan.Sweeps; k++)
                {
                    var i = lag + layout.SweepStart(k);
                    if (i < rec.Length)
                    {
                        sum += g[i];
                    }
                }
                z[lag] = Math.Abs(sum);
            }
            var best = 0;
            for (var lag = 1; lag <= maxLag; lag++)
            {
                if (z[lag] > z[best])
                {
                    best = lag;
                }
            }
            if (z[best] == 0)
            {
                return (best, 0);
            }
            var median = Median(z);
            return (best, median > 0 ? z[best] / median : double.PositiveInfinity);
        }

        /// <summary>
        /// A lost packet's run of zeros in one sweep's stretch is filled with the mean of the
        /// other sweeps' samples at the same place where theirs arrived. The sweeps are identical
        /// and on one sample clock, so their recordings differ by noise alone.
        /// </summary>
        private void FillDropouts(double[][] runs)
        {
            var lost = runs.Select(Dropouts).ToArray();
            var packets = lost.Sum(l => l.Runs);
            if (packets == 0)
            {
                return;
            }
            // The samples lost in every sweep, which stay zeros.
            var unfilled = 0;
            for (var i = 0; i < runs[0].Length; i++)
            {
                var sum = 0.0;
                var count = 0;
                for (var j = 0; j < runs.Length; j++)
                {
                    if (!lost[j].Mask[i])
                    {
                        sum += runs[j][i];
                        count++;
                    }
                }
                if (count == runs.Length)
                {
                    continue;
                }
                if (count == 0)
                {
                    unfilled++;
                    continue;
                }
                for (var k = 0; k < runs.Length; k++)
                {
                    if (lost[k].Mask[i])
                    {
                        runs[k][i] = sum / count;
                    }
                }
            }
            _warnings.Add(
                unfilled == 0
                    ? $"{packets} lost packets in the sweeps were filled in from the other sweeps."
                    : Invariant(
                        $"{packets} lost packets in the sweeps were filled in from the other sweeps, but {unfilled * 1000 / _rate:0} ms lost in every sweep stayed silent."
                    )
            );
        }

        private static (bool[] Mask, int Runs) Dropouts(double[] y)
        {
            var mask = new bool[y.Length];
            var runs = 0;
            for (var i = 0; i < y.Length; )
            {
                if (y[i] != 0)
                {
                    i++;
                    continue;
                }
                var j = i;
                while (j < y.Length && y[j] == 0)
                {
                    j++;
                }
                if (j - i >= DropoutMinSamples)
                {
                    Array.Fill(mask, true, i, j - i);
                    runs++;
                }
                i = j;
            }
            return (mask, runs);
        }

        private double[] Grid()
        {
            var low = _passLow;
            var high = _passHigh;
            var grid = new double[GridPoints];
            for (var j = 0; j < GridPoints; j++)
            {
                grid[j] = low * Math.Pow(high / low, (double)j / (GridPoints - 1));
            }
            return grid;
        }

        private ResonanceResult Fail(ResonanceFailure failure, string error) =>
            new(null, error, [], 0, 0, 0, _delayMs, searchLow, searchHigh, [], [], [])
            {
                Failure = failure,
                Warnings = _warnings.ToArray(),
            };

        private string Seconds(int samples) => (samples / _rate).ToString("0.0", CultureInfo.InvariantCulture);
    }

    private static double Median(IReadOnlyList<double> values)
    {
        var sorted = values.ToArray();
        Array.Sort(sorted);
        var mid = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[mid] : 0.5 * (sorted[mid - 1] + sorted[mid]);
    }
}
