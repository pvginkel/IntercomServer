namespace IntercomServer.ChatGpt;

/// <summary>
/// What goes on in a Live session, as far as the close-out needs it: the fragments of the user's
/// transcript, and the backend's work in hand, which is its responses running, the
/// turns whose calls are being answered before they are continued, and a <c>response.create</c>
/// sent whose response has not started. Live transcribes the user's last words after the hang-up,
/// the voice can hand them to the backend itself, and the backend reads the conversation only as
/// far as Live has transcribed it, so the close-out waits for the session to settle before it
/// hands the backend its prompt, and again before it closes the session, which cancels what the
/// backend has queued. Live refuses <c>response.create</c> while a call is unanswered
/// (<c>function_call_outputs_required</c>). Thread-safe: the receive loop, the turns'
/// continuations and the close-out all report to it.
/// </summary>
internal sealed class SessionActivity
{
    private readonly object _lock = new();
    private long _events;
    private int _running;
    private int _answering;
    private bool _awaitingResponse;

    /// <summary>A mark of what has gone on so far, for <see cref="SettledSince"/>.</summary>
    public long Mark
    {
        get
        {
            lock (_lock)
                return _events;
        }
    }

    /// <summary>
    /// True when nothing has gone on since <paramref name="mark"/> and the backend has no work in
    /// hand.
    /// </summary>
    public bool SettledSince(long mark)
    {
        lock (_lock)
            return _events == mark && _running == 0 && _answering == 0 && !_awaitingResponse;
    }

    /// <summary>Live sent a fragment of the user's transcript.</summary>
    public void Heard()
    {
        lock (_lock)
            _events++;
    }

    /// <summary>A response of the backend started (<c>response.created</c>).</summary>
    public void Created()
    {
        lock (_lock)
        {
            _events++;
            _running++;
            _awaitingResponse = false;
        }
    }

    /// <summary>
    /// A response of the backend ended. One that made calls leaves its turn in hand until they
    /// are answered (<see cref="Answered"/>).
    /// </summary>
    public void Completed(bool withCalls)
    {
        lock (_lock)
        {
            _events++;
            _running--;
            if (withCalls)
                _answering++;
        }
    }

    /// <summary>
    /// A turn's calls are answered. Continued, its <c>response.create</c> is about to be sent;
    /// otherwise the turn is over.
    /// </summary>
    public void Answered(bool continued)
    {
        lock (_lock)
        {
            _answering--;
            if (continued)
                _awaitingResponse = true;
        }
    }

    /// <summary>A <c>response.create</c> that starts a turn of its own is about to be sent.</summary>
    public void Requested()
    {
        lock (_lock)
            _awaitingResponse = true;
    }
}
