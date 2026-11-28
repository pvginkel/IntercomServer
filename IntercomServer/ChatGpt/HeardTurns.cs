using System.Diagnostics;
using System.Text;
using Serilog;

namespace IntercomServer.ChatGpt;

/// <summary>
/// What the model heard the user of a device say, logged one line per turn. Live transcribes the
/// user's speech in fragments and marks no turn's end, so a turn ends once no fragment has come for
/// the pause, or when this is disposed.
/// </summary>
internal sealed class HeardTurns : IDisposable
{
    /// <summary>The pause after a fragment that ends a turn.</summary>
    public static readonly TimeSpan Pause = TimeSpan.FromSeconds(2.5);

    private static readonly ILogger Logger = Log.ForContext<HeardTurns>();

    private readonly string _deviceId;
    private readonly TimeSpan _pause;
    private readonly Lock _lock = new();
    private readonly StringBuilder _turn = new();
    private readonly Timer _timer;
    private long _lastFragment;
    private bool _disposed;

    public HeardTurns(string deviceId, TimeSpan pause)
    {
        _deviceId = deviceId;
        _pause = pause;
        _timer = new Timer(_ => OnPause());
    }

    /// <summary>Adds a fragment of the user's turn, in the order Live sent it.</summary>
    public void Add(string fragment)
    {
        lock (_lock)
        {
            if (_disposed)
                return;

            if (Stopwatch.GetElapsedTime(_lastFragment) >= _pause)
                LogTurn();

            _turn.Append(fragment);
            _lastFragment = Stopwatch.GetTimestamp();
            _timer.Change(_pause, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Logs the turn under way, if any, and takes no more.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
                return;

            _disposed = true;
            _timer.Dispose();
            LogTurn();
        }
    }

    private void OnPause()
    {
        lock (_lock)
        {
            if (_disposed)
                return;

            // A timer can fire a little before its due time by the stopwatch.
            var quiet = Stopwatch.GetElapsedTime(_lastFragment);
            if (quiet >= _pause)
                LogTurn();
            else
                _timer.Change(_pause - quiet, Timeout.InfiniteTimeSpan);
        }
    }

    private void LogTurn()
    {
        var turn = _turn.ToString().Trim();
        _turn.Clear();
        if (turn.Length > 0)
            Logger.Information("ChatGPT heard the user at {Device} say: {Transcript}", _deviceId, turn);
    }
}
