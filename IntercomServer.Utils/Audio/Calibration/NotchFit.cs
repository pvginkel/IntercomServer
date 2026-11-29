namespace IntercomServer.Utils.Audio.Calibration;

/// <summary>A playback notch: the firmware's PeakingFilter at a frequency, a gain and a Q.</summary>
internal readonly record struct Notch(double FrequencyHz, double GainDb, double Q)
{
    /// <summary>
    /// The notch's gain in dB at <paramref name="frequencyHz"/>, from the coefficients the
    /// firmware computes (esp-audio-support's PeakingFilter::set(): the RBJ cookbook's peakingEQ,
    /// in float, normalised by a0). A gain of 0 dB is the filter off.
    /// </summary>
    public double FirmwareDb(double sampleRate, double frequencyHz)
    {
        if (GainDb == 0)
        {
            return 0;
        }
        var a = MathF.Pow(10.0f, (float)GainDb / 40.0f);
        var w0 = 2.0f * MathF.PI * (float)FrequencyHz / (float)sampleRate;
        var alpha = MathF.Sin(w0) / (2.0f * (float)Q);
        var cosW0 = MathF.Cos(w0);
        var a0 = 1.0f + alpha / a;
        var coefficients = new Coefficients(
            (1.0f + alpha * a) / a0,
            -2.0f * cosW0 / a0,
            (1.0f - alpha * a) / a0,
            -2.0f * cosW0 / a0,
            (1.0f - alpha / a) / a0
        );
        var w = 2 * Math.PI * frequencyHz / sampleRate;
        return coefficients.Db(Math.Cos(w), Math.Sin(w), Math.Cos(2 * w), Math.Sin(2 * w));
    }

    /// <summary>The same coefficients in double, for the fit.</summary>
    public Coefficients Exact(double sampleRate)
    {
        var a = Math.Pow(10, GainDb / 40);
        var w0 = 2 * Math.PI * FrequencyHz / sampleRate;
        var alpha = Math.Sin(w0) / (2 * Q);
        var cosW0 = Math.Cos(w0);
        var a0 = 1 + alpha / a;
        return new Coefficients(
            (1 + alpha * a) / a0,
            -2 * cosW0 / a0,
            (1 - alpha * a) / a0,
            -2 * cosW0 / a0,
            (1 - alpha / a) / a0
        );
    }

    /// <summary>A biquad's coefficients, normalised by a0.</summary>
    public readonly record struct Coefficients(double B0, double B1, double B2, double A1, double A2)
    {
        /// <summary>|H(e^jw)| in dB, given cos and sin of w and of 2w.</summary>
        public double Db(double cos1, double sin1, double cos2, double sin2)
        {
            var nr = B0 + B1 * cos1 + B2 * cos2;
            var ni = B1 * sin1 + B2 * sin2;
            var dr = 1 + A1 * cos1 + A2 * cos2;
            var di = A1 * sin1 + A2 * sin2;
            return 10 * Math.Log10((nr * nr + ni * ni) / (dr * dr + di * di));
        }
    }
}

/// <summary>
/// The playback notch fitted to a measured peak, so that it flattens the peak: the firmware's
/// PeakingFilter at the plan's sample rate, its frequency, gain and Q chosen by least squares
/// against the mean response in dB around the peak, with a free baseline offset.
/// </summary>
/// <remarks>
/// The fit's points are the response on a 1/192-octave grid over the search band. The peak's lobe
/// runs from the peak down either side to the first minimum the response rises more than 1 dB
/// from; the fit takes the part of the lobe above three quarters of the way down from the peak to
/// the higher of the two minima. A dip beside the peak, or a slope the peak sits on, is so left out
/// rather than pulling the baseline. The frequency is held within 5% of the detected peak, the gain
/// within -10 to 0 dB, and Q within 1 to 30; the gain is then held to no more than the peak's own
/// height above the fitted baseline. The proposal is rounded to a whole hertz, 0.1 dB and Q 0.1.
/// </remarks>
internal static class NotchFit
{
    public const double MaxCutDb = 10;
    public const double MinQ = 1;
    public const double MaxQ = 30;
    private const int PointsPerOctave = 192;
    private const double LobeHysteresisDb = 1;
    private const double RegionDepth = 0.75;
    private const double FrequencyRange = 0.05;

    /// <summary>The notch, rounded, that flattens the mean response's peak near detectedHz.</summary>
    public static Notch Fit(
        double[] meanPower,
        double binHz,
        double sampleRate,
        double searchLowHz,
        double searchHighHz,
        double detectedHz
    )
    {
        var count = (int)Math.Ceiling(PointsPerOctave * Math.Log2(searchHighHz / searchLowHz)) + 1;
        var grid = new double[count];
        for (var j = 0; j < count; j++)
        {
            grid[j] = searchLowHz * Math.Pow(searchHighHz / searchLowHz, (double)j / (count - 1));
        }
        var response = SweepResponse.OnGrid(meanPower, binHz, grid).Select(SweepResponse.Db).ToArray();

        // The peak, its lobe and the part of the lobe the fit takes.
        var peak = 0;
        for (var j = 1; j < count; j++)
        {
            if (response[j] > response[peak])
            {
                peak = j;
            }
        }
        var left = Walk(response, peak, -1);
        var right = Walk(response, peak, +1);
        var level =
            response[peak] - RegionDepth * (response[peak] - Math.Max(response[left], response[right]));
        var first = peak;
        while (first > left && response[first - 1] >= level)
        {
            first--;
        }
        var last = peak;
        while (last < right && response[last + 1] >= level)
        {
            last++;
        }
        first = Math.Max(0, Math.Min(first, peak - 2));
        last = Math.Min(count - 1, Math.Max(last, peak + 2));

        var problem = new Problem(sampleRate, grid[first..(last + 1)], response[first..(last + 1)]);
        var low = Math.Max(detectedHz * (1 - FrequencyRange), grid[first]);
        var high = Math.Min(detectedHz * (1 + FrequencyRange), grid[last]);
        if (!(low < high))
        {
            low = high = Math.Clamp(detectedHz, grid[first], grid[last]);
        }
        double[] lower = [low, -MaxCutDb, Math.Log(MinQ)];
        double[] upper = [high, 0, Math.Log(MaxQ)];

        // A coarse search for the start, then a compass search down to well below the rounding.
        var best = new[] { low, -MaxCutDb / 2, Math.Log(4) };
        var bestCost = double.MaxValue;
        for (var f = low; f <= high + 1e-9; f += Math.Max(1, (high - low) / 40))
        {
            for (var g = -MaxCutDb; g < 0; g += 0.5)
            {
                for (var lnQ = lower[2]; lnQ <= upper[2] + 1e-9; lnQ += Math.Log(1.1))
                {
                    var cost = problem.Cost([f, g, lnQ], out _);
                    if (cost < bestCost)
                    {
                        bestCost = cost;
                        best = [f, g, lnQ];
                    }
                }
            }
        }
        best = Refine(problem, best, lower, upper, [0.25, 0.25, 0.05], fixedGain: false);

        // The cut stays within the peak's own height above the baseline the fit puts under it.
        problem.Cost(best, out var baseline);
        var height = response[peak] - baseline;
        if (-best[1] > height)
        {
            best[1] = -Math.Max(0, height);
            best = Refine(problem, best, lower, upper, [0.25, 0.25, 0.05], fixedGain: true);
        }

        var gain = Math.Round(best[1], 1);
        return gain >= 0
            ? new Notch(0, 0, 0)
            : new Notch(Math.Round(best[0]), gain, Math.Clamp(Math.Round(Math.Exp(best[2]), 1), MinQ, MaxQ));
    }

    // From the peak down one side to the lowest point before the response rises more than the
    // hysteresis above it, or the band's edge.
    private static int Walk(double[] response, int peak, int step)
    {
        var minimum = peak;
        for (var j = peak + step; j >= 0 && j < response.Length; j += step)
        {
            if (response[j] < response[minimum])
            {
                minimum = j;
            }
            else if (response[j] > response[minimum] + LobeHysteresisDb)
            {
                break;
            }
        }
        return minimum;
    }

    private static double[] Refine(
        Problem problem,
        double[] start,
        double[] lower,
        double[] upper,
        double[] steps,
        bool fixedGain
    )
    {
        var best = (double[])start.Clone();
        var bestCost = problem.Cost(best, out _);
        steps = (double[])steps.Clone();
        while (steps[0] > 1e-3 || steps[1] > 1e-3 || steps[2] > 1e-4)
        {
            var improved = false;
            for (var p = 0; p < 3; p++)
            {
                if (p == 1 && fixedGain)
                {
                    continue;
                }
                foreach (var sign in (ReadOnlySpan<double>)[1, -1])
                {
                    var candidate = (double[])best.Clone();
                    candidate[p] = Math.Clamp(best[p] + sign * steps[p], lower[p], upper[p]);
                    var cost = problem.Cost(candidate, out _);
                    if (cost < bestCost)
                    {
                        bestCost = cost;
                        best = candidate;
                        improved = true;
                    }
                }
            }
            if (!improved)
            {
                for (var p = 0; p < 3; p++)
                {
                    steps[p] /= 2;
                }
            }
        }
        return best;
    }

    /// <summary>
    /// The least-squares problem: the response plus the notch in dB, against the best constant,
    /// the baseline; its parameters are the frequency, the gain and ln Q.
    /// </summary>
    private sealed class Problem
    {
        private readonly double _sampleRate;
        private readonly double[] _response;
        private readonly double[] _cos1;
        private readonly double[] _sin1;
        private readonly double[] _cos2;
        private readonly double[] _sin2;

        public Problem(double sampleRate, double[] frequencies, double[] response)
        {
            _sampleRate = sampleRate;
            _response = response;
            _cos1 = new double[frequencies.Length];
            _sin1 = new double[frequencies.Length];
            _cos2 = new double[frequencies.Length];
            _sin2 = new double[frequencies.Length];
            for (var i = 0; i < frequencies.Length; i++)
            {
                var w = 2 * Math.PI * frequencies[i] / sampleRate;
                _cos1[i] = Math.Cos(w);
                _sin1[i] = Math.Sin(w);
                _cos2[i] = Math.Cos(2 * w);
                _sin2[i] = Math.Sin(2 * w);
            }
        }

        public double Cost(double[] p, out double baseline)
        {
            var coefficients = new Notch(p[0], p[1], Math.Exp(p[2])).Exact(_sampleRate);
            Span<double> corrected = _response.Length <= 512 ? stackalloc double[_response.Length] : new double[_response.Length];
            var sum = 0.0;
            for (var i = 0; i < _response.Length; i++)
            {
                corrected[i] = _response[i] + coefficients.Db(_cos1[i], _sin1[i], _cos2[i], _sin2[i]);
                sum += corrected[i];
            }
            baseline = sum / _response.Length;
            var cost = 0.0;
            foreach (var v in corrected)
            {
                cost += (v - baseline) * (v - baseline);
            }
            return cost;
        }
    }
}
