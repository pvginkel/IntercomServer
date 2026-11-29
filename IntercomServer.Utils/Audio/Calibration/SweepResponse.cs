namespace IntercomServer.Utils.Audio.Calibration;

/// <summary>
/// One sweep's frequency response, measured the Farina way: the recording deconvolved by what was
/// sent, the linear impulse response windowed out of it, and its zero-padded spectrum. An
/// exponential sweep puts the n-th harmonic's response L·ln(n) before the linear one, where
/// f(t) = f0·e^(t/L), so a window that starts just before the linear response's peak leaves the
/// harmonics out.
/// </summary>
internal sealed record SweepResponse(double[] Power, double BinHz, int ImpulsePeak, double FrequencyHz)
{
    // The linear impulse response's window: from 10 ms before its peak, 200 ms in all, faded in
    // over 3 ms and out over its last quarter. A case resonance of Q 16 at 220 Hz decays by
    // 60 dB in about 150 ms, so the window holds it whole.
    public const double WindowSeconds = 0.2;
    public const double WindowPreSeconds = 0.01;
    private const double FadeInSeconds = 0.003;

    // How far from where it is expected the linear response's peak is looked for.
    private const double PeakSearchSeconds = 0.05;

    // The spectrum's bins are at most this wide; the peak is refined below one.
    private const double MaxBinHz = 0.25;

    // Inside the passband the deconvolution divides, regularised this far below the sent
    // signal's strongest bin; outside it the regulariser is that bin, which keeps the response
    // there near zero.
    private const double InBandRegularisation = 1e-6;

    /// <summary>
    /// Deconvolves <paramref name="sent"/> out of <paramref name="recorded"/> and measures the
    /// linear response's power spectrum and its peak in [searchLowHz, searchHighHz].
    /// <paramref name="expectedPeak"/> is where the impulse response's peak is expected, in
    /// samples of delay from <paramref name="sent"/> to <paramref name="recorded"/>.
    /// </summary>
    public static SweepResponse Measure(
        ReadOnlySpan<double> sent,
        ReadOnlySpan<double> recorded,
        double sampleRate,
        double passLowHz,
        double passHighHz,
        double searchLowHz,
        double searchHighHz,
        int expectedPeak = 0
    )
    {
        var window = (int)Math.Round(WindowSeconds * sampleRate);
        var pre = (int)Math.Round(WindowPreSeconds * sampleRate);
        var n = Fft.NextPowerOfTwo(Math.Max(sent.Length, recorded.Length) + window);
        var h = Deconvolve(sent, recorded, n, sampleRate, passLowHz, passHighHz);

        var radius = (int)Math.Round(PeakSearchSeconds * sampleRate);
        var peak = expectedPeak;
        var best = -1.0;
        for (var d = -radius; d <= radius; d++)
        {
            var magnitude = Math.Abs(h[Wrap(expectedPeak + d, n)]);
            if (magnitude > best)
            {
                best = magnitude;
                peak = expectedPeak + d;
            }
        }

        var nfft = Fft.NextPowerOfTwo((int)Math.Ceiling(sampleRate / MaxBinHz));
        var re = new double[nfft];
        var im = new double[nfft];
        var fadeIn = Math.Max(1, (int)Math.Round(FadeInSeconds * sampleRate));
        var fadeOut = window / 4;
        for (var i = 0; i < window; i++)
        {
            var w = 1.0;
            if (i < fadeIn)
            {
                w = 0.5 - 0.5 * Math.Cos(Math.PI * i / fadeIn);
            }
            else if (i >= window - fadeOut)
            {
                w = 0.5 + 0.5 * Math.Cos(Math.PI * (i - (window - fadeOut)) / fadeOut);
            }
            re[i] = h[Wrap(peak - pre + i, n)] * w;
        }
        Fft.Forward(re, im);

        var power = new double[nfft / 2 + 1];
        for (var k = 0; k < power.Length; k++)
        {
            power[k] = re[k] * re[k] + im[k] * im[k];
        }
        var binHz = sampleRate / nfft;
        return new SweepResponse(power, binHz, peak, PeakFrequency(power, binHz, searchLowHz, searchHighHz));
    }

    /// <summary>
    /// <paramref name="recorded"/> over <paramref name="sent"/>, circular over
    /// <paramref name="n"/> samples (a power of two at least as long as either): the impulse
    /// response, with negative delays wrapped to its end.
    /// </summary>
    public static double[] Deconvolve(
        ReadOnlySpan<double> sent,
        ReadOnlySpan<double> recorded,
        int n,
        double sampleRate,
        double passLowHz,
        double passHighHz
    )
    {
        // Both real signals go through one complex FFT, sent as its real part and recorded as
        // its imaginary part, and are separated by the transform's symmetry.
        var re = new double[n];
        var im = new double[n];
        sent.CopyTo(re);
        recorded.CopyTo(im);
        Fft.Forward(re, im);

        var max = 0.0;
        for (var k = 0; k <= n / 2; k++)
        {
            var m = (n - k) & (n - 1);
            var xr = 0.5 * (re[k] + re[m]);
            var xi = 0.5 * (im[k] - im[m]);
            max = Math.Max(max, xr * xr + xi * xi);
        }
        if (max == 0)
        {
            return new double[n];
        }

        for (var k = 0; k <= n / 2; k++)
        {
            var m = (n - k) & (n - 1);
            var xr = 0.5 * (re[k] + re[m]);
            var xi = 0.5 * (im[k] - im[m]);
            var yr = 0.5 * (im[k] + im[m]);
            var yi = -0.5 * (re[k] - re[m]);
            var f = k * sampleRate / n;
            var eps = (f > passLowHz && f < passHighHz ? InBandRegularisation : 1.0) * max;
            var d = xr * xr + xi * xi + eps;
            var hr = (yr * xr + yi * xi) / d;
            var hi = (yi * xr - yr * xi) / d;
            re[k] = hr;
            im[k] = hi;
            re[m] = hr;
            im[m] = -hi;
        }
        Fft.Inverse(re, im);
        return re;
    }

    /// <summary>
    /// The strongest bin of <paramref name="power"/> in [lowHz, highHz], refined below one bin by
    /// a parabola through it and its neighbours in dB. A maximum on the band's edge is not
    /// refined.
    /// </summary>
    public static double PeakFrequency(double[] power, double binHz, double lowHz, double highHz)
    {
        var (lo, hi) = Bins(power, binHz, lowHz, highHz);
        var k = lo;
        for (var i = lo; i <= hi; i++)
        {
            if (power[i] > power[k])
            {
                k = i;
            }
        }
        if (k == lo || k == hi)
        {
            return k * binHz;
        }
        var a = Db(power[k - 1]);
        var b = Db(power[k]);
        var c = Db(power[k + 1]);
        var denominator = a - 2 * b + c;
        var delta = denominator < 0 ? Math.Clamp(0.5 * (a - c) / denominator, -0.5, 0.5) : 0;
        return (k + delta) * binHz;
    }

    /// <summary>
    /// The prominence, in dB, of the strongest bin of <paramref name="power"/> in
    /// [lowHz, highHz]: its height above the higher of the two lowest points on either side of it
    /// within the band. This is the topographic prominence, cut off at the band's edges, so a
    /// maximum on an edge has none, and a slope into a neighbouring peak outside the band does not
    /// count as a peak.
    /// </summary>
    public static double Prominence(double[] power, double binHz, double lowHz, double highHz)
    {
        var (lo, hi) = Bins(power, binHz, lowHz, highHz);
        var k = lo;
        for (var i = lo; i <= hi; i++)
        {
            if (power[i] > power[k])
            {
                k = i;
            }
        }
        var left = power[k];
        for (var i = lo; i <= k; i++)
        {
            left = Math.Min(left, power[i]);
        }
        var right = power[k];
        for (var i = k; i <= hi; i++)
        {
            right = Math.Min(right, power[i]);
        }
        return Db(power[k]) - Db(Math.Max(left, right));
    }

    /// <summary>
    /// The mean power per sample of <paramref name="samples"/> between lowHz and highHz: a
    /// Hann-windowed periodogram, its mean removed first.
    /// </summary>
    public static double BandPower(ReadOnlySpan<double> samples, double sampleRate, double lowHz, double highHz)
    {
        if (samples.Length < 2)
        {
            return 0;
        }
        var n = Fft.NextPowerOfTwo(samples.Length);
        var re = new double[n];
        var im = new double[n];
        var mean = 0.0;
        foreach (var s in samples)
        {
            mean += s;
        }
        mean /= samples.Length;
        var energy = 0.0;
        for (var i = 0; i < samples.Length; i++)
        {
            var w = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (samples.Length - 1));
            re[i] = (samples[i] - mean) * w;
            energy += w * w;
        }
        Fft.Forward(re, im);
        var sum = 0.0;
        for (var k = 1; k < n / 2; k++)
        {
            var f = k * sampleRate / n;
            if (f >= lowHz && f <= highHz)
            {
                sum += re[k] * re[k] + im[k] * im[k];
            }
        }
        // Parseval: the window's energy and the transform's length, and both halves of the
        // spectrum.
        return 2 * sum / (n * energy);
    }

    /// <summary>
    /// <paramref name="power"/> on a log-spaced <paramref name="grid"/>: each point the mean
    /// power of the bins within half a grid step of it, on a log scale, or the power interpolated
    /// at it where no bin is that close.
    /// </summary>
    public static double[] OnGrid(double[] power, double binHz, IReadOnlyList<double> grid)
    {
        var result = new double[grid.Count];
        var halfStep = grid.Count > 1 ? Math.Sqrt(grid[1] / grid[0]) : 1;
        for (var j = 0; j < grid.Count; j++)
        {
            var lo = (int)Math.Ceiling(grid[j] / halfStep / binHz);
            var hi = Math.Min(power.Length - 1, (int)Math.Floor(grid[j] * halfStep / binHz));
            if (hi >= lo)
            {
                var sum = 0.0;
                for (var k = lo; k <= hi; k++)
                {
                    sum += power[k];
                }
                result[j] = sum / (hi - lo + 1);
            }
            else
            {
                var x = grid[j] / binHz;
                var k = Math.Min(power.Length - 2, (int)Math.Floor(x));
                result[j] = power[k] + (x - k) * (power[k + 1] - power[k]);
            }
        }
        return result;
    }

    public static double Db(double power) => 10 * Math.Log10(Math.Max(power, 1e-30));

    private static (int Lo, int Hi) Bins(double[] power, double binHz, double lowHz, double highHz)
    {
        var lo = Math.Clamp((int)Math.Ceiling(lowHz / binHz), 0, power.Length - 1);
        var hi = Math.Clamp((int)Math.Floor(highHz / binHz), lo, power.Length - 1);
        return (lo, hi);
    }

    private static int Wrap(int index, int n) => ((index % n) + n) % n;
}
