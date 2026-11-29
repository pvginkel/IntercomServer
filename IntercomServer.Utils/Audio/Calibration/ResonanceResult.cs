namespace IntercomServer.Utils.Audio.Calibration;

/// <summary>
/// What <see cref="ResonanceCalibration.Analyze"/> found: the case resonance's frequency and the
/// playback notch that flattens it; or, where no peak stands out, the notch off; or
/// <see cref="Error"/>, why the measurement failed. The plot is there in each case where a
/// response was measured. The plot's
/// grid is 300 log-spaced points from StartHz·1.1 to EndHz·0.95; each point is the power response
/// averaged over the half grid step either side of it (about 1/70 octave), in dB, the mean's
/// median over the grid at 0 dB and each run shifted by the same amount. The plot's three lists are
/// empty when no response was measured (no stream found, or a recording too short) and otherwise
/// each <see cref="FrequenciesHz"/> long.
/// </summary>
public sealed record ResonanceResult(
    double? FrequencyHz, // null when it failed
    string? Error, // why, one operator-readable sentence; null on success
    IReadOnlyList<double> RunFrequenciesHz,
    double SpreadHz,
    double ProminenceDb,
    double SnrDb,
    double DelayMs, // where the stream starts in the recording
    double SearchLowHz,
    double SearchHighHz,
    IReadOnlyList<double> FrequenciesHz, // the plot's grid
    IReadOnlyList<double> ResponseDb, // mean of the runs
    IReadOnlyList<IReadOnlyList<double>> RunResponsesDb
)
{
    /// <summary>Which check failed; null on success.</summary>
    public ResonanceFailure? Failure { get; init; }

    /// <summary>
    /// The proposed notch's frequency, a whole hertz: fitted, or <see cref="FrequencyHz"/> rounded
    /// where the cut is capped at 10 dB; null when it is off or failed.
    /// </summary>
    public double? NotchHz { get; init; }

    /// <summary>
    /// The proposed notch's gain, 0.1 dB, from -10 to below 0; 0 when it is off (no peak stands out
    /// in the search band); null when the measurement failed.
    /// </summary>
    public double? NotchDb { get; init; }

    /// <summary>The proposed notch's Q, to 0.1, from 1 to 30; null when it is off or failed.</summary>
    public double? NotchQ { get; init; }

    /// <summary>
    /// <see cref="ResponseDb"/> with the proposed notch, as rounded and as the firmware computes
    /// it, applied: the same grid and normalisation. Equal to ResponseDb when the notch is off;
    /// empty when the measurement failed (<see cref="NotchDb"/> null).
    /// </summary>
    public IReadOnlyList<double> CorrectedResponseDb { get; init; } = [];

    /// <summary>
    /// What the operator may want to know that did not fail the calibration, one sentence each:
    /// lost packets filled in, a few clipped samples.
    /// </summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>
/// The check a calibration failed, in the order they are made. No peak in the search band is no
/// failure: it proposes the notch off.
/// </summary>
public enum ResonanceFailure
{
    /// <summary>The recording cannot hold the stream, or stops before its end.</summary>
    TooShort,

    /// <summary>No sweep was found in the recording.</summary>
    NoStream,

    /// <summary>The microphone clipped on too many samples.</summary>
    Clipped,

    /// <summary>The sweeps were too little above the microphone's noise.</summary>
    LowSnr,

    /// <summary>The runs disagree on the peak's frequency.</summary>
    Spread,
}
