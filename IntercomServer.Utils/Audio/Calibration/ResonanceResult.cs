namespace IntercomServer.Utils.Audio.Calibration;

/// <summary>
/// What <see cref="ResonanceCalibration.Analyze"/> found: the case resonance's frequency, or
/// <see cref="Error"/>, why it found none, and the plot either way where it has one. The plot's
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
    /// What the operator may want to know that did not fail the calibration, one sentence each:
    /// lost packets filled in, a few clipped samples.
    /// </summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>The check a calibration failed, in the order they are made.</summary>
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

    /// <summary>No peak stands out in the search band.</summary>
    NoPeak,

    /// <summary>The runs disagree on the peak's frequency.</summary>
    Spread,
}
