using System.Buffers;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace IntercomServer.ChatGpt;

/// <summary>
/// The bridge's client of OpenAI's Live API: one session over a WebSocket at <see cref="Endpoint"/>,
/// authenticated with the server's API key, which never leaves the server. No OpenAI SDK for .NET
/// speaks Live. A session starts with what Live fixes for its whole life (<see cref="LiveSessionOptions"/>),
/// then takes the microphone through <see cref="AppendInputAudioAsync"/> and hands on what OpenAI
/// sends through <see cref="ReceiveAllAsync"/>, which one reader takes. Sends may come from any
/// thread; they go out one at a time.
/// </summary>
internal sealed class LiveSession : IDisposable
{
    public static readonly Uri Endpoint = new("wss://api.openai.com/v1/live/sessions");

    private readonly ClientWebSocket _socket;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    private LiveSession(ClientWebSocket socket, LiveStarted started)
    {
        _socket = socket;
        Id = started.SessionId;
        Model = started.Model;
    }

    /// <summary>The session's id, as OpenAI started it.</summary>
    public string Id { get; }

    /// <summary>The Live model OpenAI started the session on.</summary>
    public string Model { get; }

    /// <summary>
    /// The PCM rate of a session for a microphone at <paramref name="microphoneRate"/>: Live takes
    /// 16 or 24 kHz, one rate for both directions, so a microphone at either is taken as it is, one
    /// at or below 16 kHz at 16 kHz and any other at 24 kHz.
    /// </summary>
    public static int RateFor(int microphoneRate) => microphoneRate <= 16000 ? 16000 : 24000;

    /// <summary>
    /// Opens a session and starts it with <paramref name="options"/>, returning once OpenAI has
    /// started it. Throws <see cref="LiveSessionException"/> when OpenAI refuses it.
    /// </summary>
    public static async Task<LiveSession> StartAsync(
        string apiKey,
        LiveSessionOptions options,
        CancellationToken cancellationToken
    )
    {
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {apiKey}");
        try
        {
            await socket.ConnectAsync(Endpoint, cancellationToken);
            await SendAsync(socket, StartMessage(options), cancellationToken);

            // Nothing else is sent before OpenAI answers session.start.
            while (await ReceiveAsync(socket, cancellationToken) is { } message)
            {
                switch (Parse(message))
                {
                    case LiveStarted started:
                        return new LiveSession(socket, started);
                    case LiveError error:
                        throw new LiveSessionException(error);
                    case LiveClosed closed:
                        throw new LiveSessionException($"OpenAI closed the Live session as it started: {closed.Reason}");
                }
            }

            throw new LiveSessionException("OpenAI closed the connection before the Live session started.");
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>The <c>session.start</c> event that starts a session with <paramref name="options"/>.</summary>
    internal static JsonObject StartMessage(LiveSessionOptions options) =>
        new()
        {
            ["type"] = "session.start",
            ["session"] = new JsonObject
            {
                ["model"] = options.Model,
                ["instructions"] = options.Instructions,
                ["audio"] = new JsonObject
                {
                    ["format"] = new JsonObject { ["type"] = "audio/pcm", ["rate"] = options.SampleRate },
                    ["output"] = new JsonObject { ["voice"] = options.Voice },
                },
                ["delegation"] = new JsonObject
                {
                    ["type"] = "responses",
                    ["responses"] = new JsonObject { ["model"] = options.BackendModel },
                },
                ["input"] = new JsonArray(
                    new JsonObject
                    {
                        ["type"] = "message",
                        ["role"] = "developer",
                        ["content"] = new JsonArray(
                            new JsonObject { ["type"] = "input_text", ["text"] = options.Greeting }
                        ),
                    }
                ),
            },
        };

    /// <summary>Sends the model mono 16-bit PCM at the session's rate.</summary>
    public Task AppendInputAudioAsync(byte[] pcm, CancellationToken cancellationToken) =>
        SendLockedAsync(
            new JsonObject
            {
                ["type"] = "session.input_audio.append",
                ["audio"] = Convert.ToBase64String(pcm),
            },
            cancellationToken
        );

    /// <summary>
    /// Asks OpenAI to close the session. <see cref="ReceiveAllAsync"/> ends once it has, with
    /// <see cref="LiveClosed"/>.
    /// </summary>
    public Task CloseAsync(CancellationToken cancellationToken) =>
        SendLockedAsync(new JsonObject { ["type"] = "session.close" }, cancellationToken);

    /// <summary>
    /// What OpenAI sends, in order, until the session closes: <see cref="LiveClosed"/> is the last,
    /// or the connection drops.
    /// </summary>
    public async IAsyncEnumerable<LiveEvent> ReceiveAllAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        while (await ReceiveAsync(_socket, cancellationToken) is { } message)
        {
            var received = Parse(message);
            yield return received;

            if (received is LiveClosed)
                yield break;
        }
    }

    public void Dispose() => _socket.Dispose();

    private async Task SendLockedAsync(JsonObject message, CancellationToken cancellationToken)
    {
        await _sendLock.WaitAsync(cancellationToken);
        try
        {
            await SendAsync(_socket, message, cancellationToken);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private static Task SendAsync(ClientWebSocket socket, JsonObject message, CancellationToken cancellationToken) =>
        socket.SendAsync(
            JsonSerializer.SerializeToUtf8Bytes(message),
            WebSocketMessageType.Text,
            endOfMessage: true,
            cancellationToken
        );

    // One whole message, or null once OpenAI closes the connection.
    private static async Task<byte[]?> ReceiveAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        var message = new ArrayBufferWriter<byte>();
        while (true)
        {
            var result = await socket.ReceiveAsync(message.GetMemory(16 * 1024), cancellationToken);
            if (result.MessageType == WebSocketMessageType.Close)
                return null;

            message.Advance(result.Count);
            if (result.EndOfMessage)
                return message.WrittenSpan.ToArray();
        }
    }

    internal static LiveEvent Parse(byte[] message)
    {
        using var document = JsonDocument.Parse(message);
        var root = document.RootElement;
        var type = root.GetProperty("type").GetString()!;

        return type switch
        {
            "session.started" => new LiveStarted(
                root.GetProperty("session").GetProperty("id").GetString()!,
                root.GetProperty("session").GetProperty("model").GetString()!
            ),
            "session.output_audio.delta" => new LiveOutputAudio(root.GetProperty("delta").GetBytesFromBase64()),
            "session.input_transcript.delta" => new LiveInputTranscript(
                root.GetProperty("delta").GetString()!,
                root.GetProperty("start_ms").GetDouble(),
                root.GetProperty("end_ms").GetDouble()
            ),
            "session.output_transcript.delta" => new LiveOutputTranscript(
                root.GetProperty("delta").GetString()!,
                root.GetProperty("start_ms").GetDouble(),
                root.GetProperty("end_ms").GetDouble()
            ),
            "error" => new LiveError(
                OptionalString(root.GetProperty("error"), "code"),
                OptionalString(root.GetProperty("error"), "message")
            ),
            "session.closed" => new LiveClosed(OptionalString(root, "reason")),
            _ => new LiveOther(type, root.GetRawText()),
        };
    }

    private static string? OptionalString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}

/// <summary>What a Live session fixes at its start.</summary>
/// <param name="Model">The Live model.</param>
/// <param name="Instructions">The voice model's instructions.</param>
/// <param name="SampleRate">The PCM rate of the session's audio, both ways (<see cref="LiveSession.RateFor"/>).</param>
/// <param name="Voice">The model's voice.</param>
/// <param name="BackendModel">The model the session delegates to through Responses delegation.</param>
/// <param name="Greeting">A developer message in the session's startup input.</param>
internal sealed record LiveSessionOptions(
    string Model,
    string Instructions,
    int SampleRate,
    string Voice,
    string BackendModel,
    string Greeting
);

/// <summary>An event a Live session sends.</summary>
internal abstract record LiveEvent;

/// <summary><c>session.started</c>: the session is up.</summary>
internal sealed record LiveStarted(string SessionId, string Model) : LiveEvent;

/// <summary><c>session.output_audio.delta</c>: the model's mono 16-bit PCM at the session's rate.</summary>
internal sealed record LiveOutputAudio(byte[] Pcm) : LiveEvent;

/// <summary>
/// <c>session.input_transcript.delta</c>: a fragment of what the model heard, its times in
/// milliseconds from the session's start. No event marks a turn's end.
/// </summary>
internal sealed record LiveInputTranscript(string Delta, double StartMs, double EndMs) : LiveEvent;

/// <summary><c>session.output_transcript.delta</c>: a fragment of what the model says.</summary>
internal sealed record LiveOutputTranscript(string Delta, double StartMs, double EndMs) : LiveEvent;

/// <summary><c>error</c>: OpenAI refused a command.</summary>
internal sealed record LiveError(string? Code, string? Message) : LiveEvent;

/// <summary><c>session.closed</c>: the session is over.</summary>
internal sealed record LiveClosed(string? Reason) : LiveEvent;

/// <summary>An event the bridge does not act on.</summary>
internal sealed record LiveOther(string Type, string Json) : LiveEvent;

/// <summary>OpenAI refused to start a Live session.</summary>
internal sealed class LiveSessionException : Exception
{
    public LiveSessionException(LiveError error)
        : base($"OpenAI refused the Live session: {error.Code} {error.Message}") { }

    public LiveSessionException(string message)
        : base(message) { }
}
