using System.Diagnostics;
using System.Text.Json.Nodes;
using Serilog;

namespace IntercomServer.ChatGpt;

/// <summary>
/// Sends a Live session's messages one at a time, from any thread. A send that has not returned
/// within the limit is logged as a warning, naming its type and whether it is in the socket, which
/// it leaves once OpenAI reads the connection, or queued behind the send that is; and logged again
/// when it ends, with how long it took. The microphone goes to Live through these sends, so one
/// that never returns leaves the model deaf.
/// </summary>
internal sealed class LiveSender
{
    /// <summary>How long a send may take before it is logged.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    private static readonly ILogger Logger = Log.ForContext<LiveSender>();

    private readonly string _session;
    private readonly Func<JsonObject, CancellationToken, Task> _send;
    private readonly TimeSpan _limit;
    private readonly SemaphoreSlim _turn = new(1, 1);
    private JsonObject? _inSocket;

    /// <param name="session">The Live session's id, which the log names.</param>
    /// <param name="send">Sends one message through the session's socket.</param>
    /// <param name="limit">How long a send may take before it is logged.</param>
    public LiveSender(string session, Func<JsonObject, CancellationToken, Task> send, TimeSpan limit)
    {
        _session = session;
        _send = send;
        _limit = limit;
    }

    /// <summary>Sends <paramref name="message"/> once the sends before it have returned.</summary>
    public async Task SendAsync(JsonObject message, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var sent = SendInTurnAsync(message, cancellationToken);

        if (!sent.IsCompleted)
        {
            using var returned = new CancellationTokenSource();
            var limit = Task.Delay(_limit, returned.Token);
            var first = await Task.WhenAny(sent, limit);
            returned.Cancel();

            if (first == limit)
            {
                await WatchAsync(message, sent, started);
                return;
            }
        }

        await sent;
    }

    private async Task SendInTurnAsync(JsonObject message, CancellationToken cancellationToken)
    {
        await _turn.WaitAsync(cancellationToken);
        try
        {
            Volatile.Write(ref _inSocket, message);
            await _send(message, cancellationToken);
        }
        finally
        {
            Volatile.Write(ref _inSocket, null);
            _turn.Release();
        }
    }

    // Logs a send that is past the limit, and again when it ends, however it ends.
    private async Task WatchAsync(JsonObject message, Task sent, long started)
    {
        var where = Volatile.Read(ref _inSocket) switch
        {
            var inSocket when ReferenceEquals(inSocket, message) => "it is in the socket",
            { } inSocket => $"it is queued behind a {TypeOf(inSocket)} send",
            null => "it is queued for its turn",
        };
        Logger.Warning(
            "A {Type} send to Live session {Session} has not returned after {Limit} s: {Where}",
            TypeOf(message),
            _session,
            _limit.TotalSeconds,
            where
        );

        try
        {
            await sent;
        }
        finally
        {
            Logger.Warning(
                "The {Type} send to Live session {Session} ended after {Seconds:F1} s",
                TypeOf(message),
                _session,
                Stopwatch.GetElapsedTime(started).TotalSeconds
            );
        }
    }

    private static string TypeOf(JsonObject message) => (string)message["type"]!;
}
