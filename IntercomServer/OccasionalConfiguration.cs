using System.Globalization;

namespace IntercomServer;

/// <summary>
/// When the occasional player plays, and how long it waits between its moments. Populated from
/// environment variables in <c>Program.cs</c>. The loudness its sound is levelled to, and the
/// devices it may not draw, are settings the server keeps at run time, <see cref="ServerSettings"/>.
/// </summary>
internal class OccasionalConfiguration
{
    // Task.Delay's longest wait, which a wait between moments is.
    private static readonly TimeSpan LongestDelay = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    /// <summary>
    /// The time of day, on the server's local clock, from which an occasional sound may start
    /// (<c>OCCASIONAL_WINDOW_START</c>): 08:00.
    /// </summary>
    public TimeOnly WindowStart { get; init; } = new(8, 0);

    /// <summary>
    /// The time of day from which no occasional sound starts, later than
    /// <see cref="WindowStart"/> on the same day (<c>OCCASIONAL_WINDOW_END</c>): 21:00. A sound
    /// started before it plays on past it.
    /// </summary>
    public TimeOnly WindowEnd { get; init; } = new(21, 0);

    /// <summary>The shortest wait before each moment, in whole seconds (<c>OCCASIONAL_WAIT_MIN_SECONDS</c>): 20 minutes.</summary>
    public TimeSpan ShortestWait { get; init; } = TimeSpan.FromSeconds(1200);

    /// <summary>The longest wait before each moment, in whole seconds (<c>OCCASIONAL_WAIT_MAX_SECONDS</c>): half an hour.</summary>
    public TimeSpan LongestWait { get; init; } = TimeSpan.FromSeconds(1800);

    /// <summary>Whether an occasional sound may start at <paramref name="time"/>: from the window's start, and before its end.</summary>
    public bool WindowHolds(TimeOnly time) => time >= WindowStart && time < WindowEnd;

    /// <summary>
    /// Validates the configuration at startup, throwing on a window that does not start before it
    /// ends, a shortest wait under a second, and a longest wait under the shortest or past a
    /// delay's reach.
    /// </summary>
    public void Validate()
    {
        if (WindowStart >= WindowEnd)
            throw new InvalidOperationException(
                $"OCCASIONAL_WINDOW_START ({TimeOfDay(WindowStart)}) must be earlier than OCCASIONAL_WINDOW_END "
                    + $"({TimeOfDay(WindowEnd)}): the window lies within one day."
            );

        if (ShortestWait < TimeSpan.FromSeconds(1))
            throw new InvalidOperationException("OCCASIONAL_WAIT_MIN_SECONDS must be 1 or more seconds.");

        if (LongestWait < ShortestWait || LongestWait > LongestDelay)
            throw new InvalidOperationException(
                $"OCCASIONAL_WAIT_MAX_SECONDS must be from OCCASIONAL_WAIT_MIN_SECONDS ({(long)ShortestWait.TotalSeconds}) "
                    + $"to {(long)LongestDelay.TotalSeconds} seconds."
            );
    }

    private static string TimeOfDay(TimeOnly time) => time.ToString("HH:mm", CultureInfo.InvariantCulture);
}
