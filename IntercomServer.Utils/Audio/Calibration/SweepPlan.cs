namespace IntercomServer.Utils.Audio.Calibration;

/// <summary>
/// What Calibrate plays through an intercom's speaker: a lead silence, then <see cref="Sweeps"/>
/// exponential sine sweeps from <see cref="StartHz"/> to <see cref="EndHz"/>, each followed by a
/// gap of silence. <see cref="ResonanceCalibration.BuildStream"/> makes its samples, and
/// <see cref="ResonanceCalibration.Analyze"/> reads the microphone's recording of them.
/// </summary>
public sealed record SweepPlan(
    int SampleRate, // 16000
    double StartHz, // 80
    double EndHz, // 2000
    double SweepSeconds, // 5
    double GapSeconds, // 2, silence after each sweep
    double LeadSeconds, // 1, silence before the first sweep; the noise floor is measured there
    int Sweeps, // 3
    double LevelDbfs // -30, each sweep's RMS re full scale 32768
)
{
    public static SweepPlan Default { get; } = new(16000, 80, 2000, 5, 2, 1, 3, -30);
}

/// <summary>A <see cref="SweepPlan"/> in samples, checked.</summary>
internal readonly record struct SweepLayout(
    int Lead,
    int SweepLength,
    int Gap,
    int Fade,
    double Amplitude
)
{
    // Each sweep's raised-cosine fade at either end.
    private const double FadeSeconds = 0.015;

    public int Period => SweepLength + Gap;

    public int StreamLength(int sweeps) => Lead + sweeps * Period;

    public int SweepStart(int sweep) => Lead + sweep * Period;

    public static SweepLayout Of(SweepPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var rate = plan.SampleRate;
        if (rate < 8000)
        {
            throw new ArgumentException("A sweep plan's sample rate is at least 8000 Hz.", nameof(plan));
        }
        if (!(plan.StartHz > 0 && plan.EndHz > plan.StartHz * 1.5 && plan.EndHz * 0.95 < rate / 2.0))
        {
            throw new ArgumentException(
                "A sweep plan's sweep rises from above 0 Hz, by more than half, to below the Nyquist frequency.",
                nameof(plan)
            );
        }
        if (plan.Sweeps < 1)
        {
            throw new ArgumentException("A sweep plan has at least one sweep.", nameof(plan));
        }
        if (!(plan.GapSeconds >= 0.5 && plan.LeadSeconds >= 0.25))
        {
            throw new ArgumentException(
                "A sweep plan's gaps last at least 0.5 s, for each response to die out, and its lead 0.25 s, "
                    + "for the noise floor.",
                nameof(plan)
            );
        }
        // The second harmonic's response lands L·ln 2 before the linear one; it must stay out of
        // the linear response's window.
        var l = plan.SweepSeconds / Math.Log(plan.EndHz / plan.StartHz);
        if (!(l * Math.Log(2) > SweepResponse.WindowSeconds + 0.05))
        {
            throw new ArgumentException(
                "A sweep plan's sweep is slow enough to keep its harmonics' responses out of the linear one's window.",
                nameof(plan)
            );
        }
        var amplitude = 32768 * Math.Pow(10, plan.LevelDbfs / 20) * Math.Sqrt(2);
        if (!(amplitude <= short.MaxValue && amplitude > 0))
        {
            throw new ArgumentException("A sweep plan's sweep peaks below full scale.", nameof(plan));
        }

        return new SweepLayout(
            (int)Math.Round(plan.LeadSeconds * rate),
            (int)Math.Round(plan.SweepSeconds * rate),
            (int)Math.Round(plan.GapSeconds * rate),
            (int)Math.Round(FadeSeconds * rate),
            amplitude
        );
    }
}
