namespace IntercomServer.ChatGpt;

/// <summary>
/// Configuration for the ChatGPT (OpenAI Live API) integration. Populated
/// from environment variables in <c>Program.cs</c>, mirroring how
/// <see cref="ServerConfiguration"/> is loaded.
/// </summary>
internal class ChatGptConfiguration
{
    /// <summary>OpenAI API key. When empty, the ChatGPT feature is disabled.</summary>
    public string? ApiKey { get; init; }

    /// <summary>The Live model the voice runs on.</summary>
    public string Model { get; init; } = "gpt-live-1.1";

    /// <summary>
    /// The model the Live session delegates to through Responses delegation: the backend that
    /// works out what the voice hands it.
    /// </summary>
    public string BackendModel { get; init; } = "gpt-6-luna";

    /// <summary>
    /// Culture used to format dynamic values substituted into the instructions, such as the
    /// <c>{NOW}</c> placeholder (e.g. <c>nl-NL</c>). When empty, the host's current culture.
    /// </summary>
    public string? Locale { get; init; }

    /// <summary>
    /// The Live voice, such as <c>marin</c>, fixed at the session's start. Not used where
    /// <see cref="VoiceDescription"/> is set.
    /// </summary>
    public string Voice { get; init; } = "marin";

    /// <summary>
    /// The voice the server creates in the API key's OpenAI account and speaks with in place of
    /// <see cref="Voice"/>, read from the file <c>CHATGPT_VOICE_FILE</c> names. Null when unset.
    /// </summary>
    public VoiceDescription? VoiceDescription { get; init; }

    /// <summary>
    /// The voice model's instructions, fixed at the session's start. The placeholders
    /// <c>{NOW}</c>, <c>{DEVICE_NAME}</c> and <c>{MEMORIES}</c> are filled in per conversation.
    /// </summary>
    public string Instructions { get; init; } =
        "You are a helpful, friendly voice assistant built into a home intercom. "
        + "Keep your answers short and conversational, suitable for being spoken aloud. "
        + "Hand the backend what needs a tool: remembering things, searching the web, the home's "
        + "integrations, and hanging up when the user says goodbye or clearly wants to stop.";

    /// <summary>
    /// The instructions of the backend model, which runs the tools, fixed at the session's start.
    /// The placeholders <c>{NOW}</c>, <c>{DEVICE_NAME}</c> and <c>{MEMORIES}</c> are filled in per
    /// conversation, as in <see cref="Instructions"/>.
    /// </summary>
    public string BackendInstructions { get; init; } =
        "You carry out what the voice assistant of a home intercom hands you, with your tools. "
        + "When the user says goodbye or clearly wants to stop, call the end_conversation tool to hang up.";

    /// <summary>
    /// Free-form instruction handed to the backend model, as a developer message, on its last turn
    /// after a conversation's live phase ends (the "close-out"), with the microphone muted and
    /// nothing played to the device. It can say anything: persist memory, finish a deferred request
    /// such as sending an email, etc. There is deliberately no built-in default — it is
    /// <b>required</b> when the feature is enabled (see <see cref="Validate"/>) and supplied via
    /// <c>CHATGPT_CLOSE_OUT_PROMPT_FILE</c>.
    /// </summary>
    public string CloseOutPrompt { get; init; } = "";

    /// <summary>
    /// Hard cap, in seconds, on the background close-out, after which it is abandoned so a stuck
    /// backend can't keep a session (and its MCP lease) open forever. Generous by default because
    /// the close-out may make real tool calls — loading an MCP server's tools and, say, sending an
    /// email takes several of the backend's responses. Must be greater than zero.
    /// </summary>
    public int CloseOutTimeoutSeconds { get; init; } = 30;

    /// <summary>
    /// The time limit, in seconds, on OpenAI's start of a conversation's session, after which the
    /// start fails and the device is reset. A start takes a second or so; the limit is for one
    /// OpenAI takes and never answers. Must be greater than zero.
    /// </summary>
    public int StartTimeoutSeconds { get; init; } = 10;

    /// <summary>
    /// The address of OpenAI's Live API, which a conversation's session is started at: OpenAI's own
    /// unless the test suite points it at a stand-in.
    /// </summary>
    public Uri LiveUrl { get; init; } = LiveSession.Endpoint;

    /// <summary>
    /// The address of the OpenAI account's voices, which <see cref="VoiceDescription"/> is looked up
    /// and created at: OpenAI's own unless the test suite points it at a stand-in.
    /// </summary>
    public Uri VoicesUrl { get; init; } = VoiceSetup.Endpoint;

    /// <summary>Path to the JSON file describing the MCP servers to expose as tools.</summary>
    public string McpConfigFile { get; init; } = "mcpservers.json";

    /// <summary>
    /// Root folder for persistent data. The model's memories are stored as flat <c>.md</c> files
    /// under a <c>memories/</c> sub-folder. Defaults to <c>data</c> (relative to the working
    /// directory).
    /// </summary>
    public string DataDirectory { get; init; } = "data";

    /// <summary>
    /// Debugging aid: when set, the conversation's audio is also written to WAV files in this
    /// directory — the stream received from OpenAI at the session's rate, the stream sent to the
    /// device at its output rate, the raw device microphone at its input rate, and the stream the
    /// model is handed at the session's rate. Leave empty to disable.
    /// </summary>
    public string? DebugAudioDirectory { get; init; }

    public bool IsEnabled => !string.IsNullOrEmpty(ApiKey);

    /// <summary>
    /// Validates the configuration at startup, throwing on a fatal misconfiguration so the app
    /// fails fast rather than misbehaving at runtime. When the feature is enabled a close-out
    /// prompt is mandatory: the backend is given a last close-out turn at hang-up (which may finish
    /// deferred work such as sending an email), and silently skipping it would be surprising.
    /// </summary>
    public void Validate()
    {
        if (!IsEnabled)
            return;

        if (string.IsNullOrWhiteSpace(CloseOutPrompt))
            throw new InvalidOperationException(
                "CHATGPT_CLOSE_OUT_PROMPT_FILE is required when ChatGPT is enabled (OPENAI_API_KEY "
                    + "is set): it supplies the prompt for the end-of-conversation close-out turn."
            );

        if (CloseOutTimeoutSeconds <= 0)
            throw new InvalidOperationException(
                "CHATGPT_CLOSE_OUT_TIMEOUT_SECONDS must be greater than zero."
            );

        if (StartTimeoutSeconds <= 0)
            throw new InvalidOperationException("CHATGPT_START_TIMEOUT_SECONDS must be greater than zero.");
    }
}
