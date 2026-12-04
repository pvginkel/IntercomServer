using System.Buffers;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace IntercomServer.ChatGpt;

/// <summary>
/// The bridge's client of OpenAI's Live API: one session over a WebSocket at <see cref="Endpoint"/>,
/// or the address <see cref="ChatGptConfiguration.LiveUrl"/> names instead, authenticated with the server's API key, which never leaves the server. No OpenAI SDK for .NET
/// speaks Live. A session starts with what Live fixes for its whole life (<see cref="LiveSessionOptions"/>),
/// then takes the microphone through <see cref="AppendInputAudioAsync"/> and hands on what OpenAI
/// sends through <see cref="ReceiveAllAsync"/>, which one reader takes. The backend the session
/// delegates to calls the bridge's functions (<see cref="LiveFunctionCall"/>) and its tool search
/// (<see cref="LiveToolSearch"/>); the bridge answers each through
/// <see cref="SubmitFunctionOutputAsync"/> or <see cref="SubmitToolSearchOutputAsync"/>, and resumes
/// the backend through <see cref="ContinueAsync"/>. Once the live phase is over the microphone is
/// muted (<see cref="MuteInputAsync"/>) and the backend handed the close-out
/// (<see cref="AddBackendMessageAsync"/>) before the session closes (<see cref="CloseAsync"/>), which
/// cancels what the backend has queued. Sends may come from any thread; they go out one at a time,
/// and one that has not returned within <see cref="LiveSender.Limit"/> is logged (<see cref="LiveSender"/>).
/// </summary>
internal sealed class LiveSession : IDisposable
{
    /// <summary>OpenAI's address of the Live API, which <see cref="ChatGptConfiguration.LiveUrl"/> defaults to.</summary>
    public static readonly Uri Endpoint = new("wss://api.openai.com/v1/live/sessions");

    private readonly ClientWebSocket _socket;
    private readonly LiveSender _sender;

    private LiveSession(ClientWebSocket socket, LiveStarted started)
    {
        _socket = socket;
        Id = started.SessionId;
        Model = started.Model;
        _sender = new LiveSender(
            Id,
            (message, cancellationToken) => SendAsync(socket, message, cancellationToken),
            LiveSender.Limit
        );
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
    /// Opens a session at <paramref name="endpoint"/> and starts it with <paramref name="options"/>,
    /// returning once OpenAI has started it. Throws <see cref="LiveSessionException"/> when OpenAI
    /// refuses it.
    /// </summary>
    public static async Task<LiveSession> StartAsync(
        Uri endpoint,
        string apiKey,
        LiveSessionOptions options,
        CancellationToken cancellationToken
    )
    {
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {apiKey}");
        try
        {
            await socket.ConnectAsync(endpoint, cancellationToken);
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
                    ["responses"] = new JsonObject
                    {
                        ["model"] = options.BackendModel,
                        ["instructions"] = options.BackendInstructions,
                        ["tools"] = ToolsJson(options.BackendTools),
                    },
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

    /// <summary>Has Live hear silence from here on, the session left running.</summary>
    public Task MuteInputAsync(CancellationToken cancellationToken) =>
        SendLockedAsync(MuteMessage(), cancellationToken);

    /// <summary>
    /// Adds a developer message to the backend's input, which its next response reads with what Live
    /// hands it of the conversation; it does not resume the backend.
    /// </summary>
    public Task AddBackendMessageAsync(string text, CancellationToken cancellationToken) =>
        SendLockedAsync(BackendMessage(text), cancellationToken);

    /// <summary>Answers the backend's function call <paramref name="callId"/> with <paramref name="output"/>.</summary>
    public Task SubmitFunctionOutputAsync(string callId, string output, CancellationToken cancellationToken) =>
        SendLockedAsync(FunctionOutputMessage(callId, output), cancellationToken);

    /// <summary>Resumes the backend once every call of its response is answered.</summary>
    public Task ContinueAsync(CancellationToken cancellationToken) =>
        SendLockedAsync(ContinueMessage(), cancellationToken);

    /// <summary>
    /// Answers the backend's tool search <paramref name="callId"/> with the <paramref name="tools"/>
    /// it found, which the backend can call from then on.
    /// </summary>
    public Task SubmitToolSearchOutputAsync(
        string callId,
        IEnumerable<BackendTool> tools,
        CancellationToken cancellationToken
    ) => SendLockedAsync(ToolSearchOutputMessage(callId, tools), cancellationToken);

    /// <summary>The <c>session.input_audio.mute</c> event.</summary>
    internal static JsonObject MuteMessage() => new() { ["type"] = "session.input_audio.mute" };

    /// <summary>The <c>response.item.create</c> event that adds a developer message to the backend's input.</summary>
    internal static JsonObject BackendMessage(string text) =>
        new()
        {
            ["type"] = "response.item.create",
            ["item"] = new JsonObject
            {
                ["type"] = "message",
                ["role"] = "developer",
                ["content"] = new JsonArray(new JsonObject { ["type"] = "input_text", ["text"] = text }),
            },
        };

    /// <summary>The <c>response.item.create</c> event that answers a function call.</summary>
    internal static JsonObject FunctionOutputMessage(string callId, string output) =>
        new()
        {
            ["type"] = "response.item.create",
            ["item"] = new JsonObject
            {
                ["type"] = "function_call_output",
                ["call_id"] = callId,
                ["output"] = output,
            },
        };

    /// <summary>The <c>response.create</c> event that resumes the backend.</summary>
    internal static JsonObject ContinueMessage() => new() { ["type"] = "response.create" };

    /// <summary>The <c>response.item.create</c> event that answers a tool search.</summary>
    internal static JsonObject ToolSearchOutputMessage(string callId, IEnumerable<BackendTool> tools) =>
        new()
        {
            ["type"] = "response.item.create",
            ["item"] = new JsonObject
            {
                ["type"] = "tool_search_output",
                ["call_id"] = callId,
                ["execution"] = "client",
                ["tools"] = ToolsJson(tools),
            },
        };

    private static JsonArray ToolsJson(IEnumerable<BackendTool> tools) => [.. tools.Select(tool => tool.ToJson())];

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

    private Task SendLockedAsync(JsonObject message, CancellationToken cancellationToken) =>
        _sender.SendAsync(message, cancellationToken);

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
            "response.event" => ParseBackendEvent(root),
            _ => new LiveOther(type, root.GetRawText()),
        };
    }

    // A response.event wraps an event of the backend's Responses stream. A call is read from its
    // finished output item, the one event that carries its id and arguments.
    private static LiveEvent ParseBackendEvent(JsonElement root)
    {
        var backend = root.GetProperty("event");
        switch (backend.GetProperty("type").GetString())
        {
            case "response.output_item.done":
                var item = backend.GetProperty("item");
                switch (OptionalString(item, "type"))
                {
                    case "function_call":
                        return new LiveFunctionCall(
                            item.GetProperty("call_id").GetString()!,
                            item.GetProperty("name").GetString()!,
                            item.GetProperty("arguments").GetString()!
                        );
                    case "tool_search_call" when OptionalString(item, "execution") == "client":
                        return new LiveToolSearch(
                            item.GetProperty("call_id").GetString()!,
                            item.GetProperty("arguments").GetRawText()
                        );
                    case "web_search_call"
                        when item.TryGetProperty("action", out var action)
                            && OptionalString(action, "type") == "search":
                        return new LiveWebSearch(OptionalString(action, "query"));
                }
                break;

            case "response.created":
                return new LiveResponseCreated();

            case "response.completed" or "response.failed" or "response.incomplete":
                var response = backend.GetProperty("response");
                return new LiveResponseDone(
                    response.GetProperty("status").GetString()!,
                    response.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object
                        ? OptionalString(error, "message")
                        : null
                );
        }

        return new LiveOther(root.GetProperty("type").GetString()!, root.GetRawText());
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
/// <param name="BackendInstructions">The backend model's instructions.</param>
/// <param name="BackendTools">The backend's tools at the start; its tool search adds to them.</param>
/// <param name="Greeting">A developer message in the session's startup input.</param>
internal sealed record LiveSessionOptions(
    string Model,
    string Instructions,
    int SampleRate,
    string Voice,
    string BackendModel,
    string BackendInstructions,
    IReadOnlyList<BackendTool> BackendTools,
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

/// <summary>
/// The backend called the bridge's function <paramref name="Name"/>. Its <paramref name="Arguments"/>
/// are a JSON string; <see cref="LiveSession.SubmitFunctionOutputAsync"/> answers it by <paramref name="CallId"/>.
/// </summary>
internal sealed record LiveFunctionCall(string CallId, string Name, string Arguments) : LiveEvent;

/// <summary>
/// The backend called the bridge's tool search (<see cref="ClientToolSearch"/>) with
/// <paramref name="Arguments"/>, a JSON object; <see cref="LiveSession.SubmitToolSearchOutputAsync"/>
/// answers it by <paramref name="CallId"/>.
/// </summary>
internal sealed record LiveToolSearch(string CallId, string Arguments) : LiveEvent;

/// <summary>
/// The backend searched the web through OpenAI's hosted web search, for <paramref name="Query"/>
/// where the search names it.
/// </summary>
internal sealed record LiveWebSearch(string? Query) : LiveEvent;

/// <summary>A response of the backend started.</summary>
internal sealed record LiveResponseCreated : LiveEvent;

/// <summary>
/// A response of the backend ended, <paramref name="Status"/> <c>completed</c>, <c>failed</c> or
/// <c>incomplete</c>, its calls all made before it.
/// </summary>
internal sealed record LiveResponseDone(string Status, string? Error) : LiveEvent;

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
