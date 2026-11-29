namespace IntercomServer.Utils.Audio.Calibration;

/// <summary>
/// An in-place iterative radix-2 complex FFT over split real and imaginary arrays, whose length
/// is a power of two. The forward transform is X[k] = Σ x[n] e^(-2πikn/N); the inverse divides
/// by N, so the two round-trip.
/// </summary>
internal static class Fft
{
    public static int NextPowerOfTwo(int value)
    {
        var n = 1;
        while (n < value)
        {
            n <<= 1;
        }
        return n;
    }

    public static void Forward(double[] re, double[] im) => Transform(re, im, inverse: false);

    public static void Inverse(double[] re, double[] im)
    {
        Transform(re, im, inverse: true);
        var scale = 1.0 / re.Length;
        for (var i = 0; i < re.Length; i++)
        {
            re[i] *= scale;
            im[i] *= scale;
        }
    }

    private static void Transform(double[] re, double[] im, bool inverse)
    {
        var n = re.Length;
        if (im.Length != n || n == 0 || (n & (n - 1)) != 0)
        {
            throw new ArgumentException("The FFT takes two arrays of one power-of-two length.");
        }

        for (int i = 1, j = 0; i < n; i++)
        {
            var bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1)
            {
                j ^= bit;
            }
            j ^= bit;
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }

        // One table of e^(∓2πik/N) for k < N/2 serves every stage, at a stride.
        var half = n / 2;
        var cos = new double[Math.Max(half, 1)];
        var sin = new double[Math.Max(half, 1)];
        var sign = inverse ? 1.0 : -1.0;
        for (var k = 0; k < half; k++)
        {
            var angle = 2 * Math.PI * k / n;
            cos[k] = Math.Cos(angle);
            sin[k] = sign * Math.Sin(angle);
        }

        for (var size = 2; size <= n; size <<= 1)
        {
            var span = size >> 1;
            var stride = n / size;
            for (var start = 0; start < n; start += size)
            {
                for (var k = 0; k < span; k++)
                {
                    var wr = cos[k * stride];
                    var wi = sin[k * stride];
                    var a = start + k;
                    var b = a + span;
                    var tr = re[b] * wr - im[b] * wi;
                    var ti = re[b] * wi + im[b] * wr;
                    re[b] = re[a] - tr;
                    im[b] = im[a] - ti;
                    re[a] += tr;
                    im[a] += ti;
                }
            }
        }
    }
}
