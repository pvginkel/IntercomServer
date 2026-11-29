using System.Diagnostics;
using System.Text;
using Serilog;

namespace IntercomServer.ChatGpt;

/// <summary>
/// What the model said to the user of a device, logged one line per response with its times in the
/// session, so that it reads beside what the model heard (<see cref="HeardTurns"/>). Live sends the
/// model's transcript in fragments, each with its times, and marks no response's end, so a response
/// ends at a gap in the model's speech by those times, once no fragment has come for the quiet, or
/// when this is disposed.
/// </summary>
internal sealed class SaidResponses : IDisposable
{
    /// <summary>
    /// The gap in the model's speech that ends a response: longer than its pauses between sentences,
    /// shorter than the user's words and the model's wait between two of its responses.
    /// </summary>
    public static readonly TimeSpan Gap = TimeSpan.FromSeconds(1);

    /// <summary>
    /// The quiet after a fragment that ends a response, a heard turn's pause, longer than the gap so
    /// that a fragment Live delivers late still joins its response.
    /// </summary>
    public static readonly TimeSpan Quiet = HeardTurns.Pause;

    private static readonly ILogger Logger = Log.ForContext<SaidResponses>();

    private readonly string _deviceId;
    private readonly double _gapMs;
    private readonly TimeSpan _quiet;
    private readonly Lock _lock = new();
    private readonly StringBuilder _response = new();
    private readonly Timer _timer;
    private double _startMs;
    private double _endMs;
    private long _lastFragment;
    private bool _disposed;

    public SaidResponses(string deviceId, TimeSpan gap, TimeSpan quiet)
    {
        _deviceId = deviceId;
        _gapMs = gap.TotalMilliseconds;
        _quiet = quiet;
        _timer = new Timer(_ => OnQuiet());
    }

    /// <summary>
    /// Adds a fragment of the model's speech, in the order Live sent it, its times in milliseconds
    /// from the session's start.
    /// </summary>
    public void Add(string fragment, double startMs, double endMs)
    {
        lock (_lock)
        {
            if (_disposed)
                return;

            if (
                _response.Length > 0
                && (startMs - _endMs >= _gapMs || Stopwatch.GetElapsedTime(_lastFragment) >= _quiet)
            )
                LogResponse();

            if (_response.Length == 0)
                _startMs = startMs;
            _response.Append(fragment);
            _endMs = endMs;
            _lastFragment = Stopwatch.GetTimestamp();
            _timer.Change(_quiet, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Logs the response under way, if any, and takes no more.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
                return;

            _disposed = true;
            _timer.Dispose();
            LogResponse();
        }
    }

    private void OnQuiet()
    {
        lock (_lock)
        {
            if (_disposed)
                return;

            // A timer can fire a little before its due time by the stopwatch.
            var quiet = Stopwatch.GetElapsedTime(_lastFragment);
            if (quiet >= _quiet)
                LogResponse();
            else
                _timer.Change(_quiet - quiet, Timeout.InfiniteTimeSpan);
        }
    }

    private void LogResponse()
    {
        var response = _response.ToString().Trim();
        _response.Clear();
        if (response.Length > 0)
            Logger.Information(
                "ChatGPT said to the user at {Device}, {StartMs} to {EndMs} ms into the session: {Transcript}",
                _deviceId,
                (long)_startMs,
                (long)_endMs,
                response
            );
    }
}
