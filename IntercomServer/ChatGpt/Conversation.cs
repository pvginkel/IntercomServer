using System.Globalization;
using System.Net;
using IntercomServer.ChatGpt.Audio;
using IntercomServer.Utils;
using IntercomServer.Utils.Audio;
using NAudio.Wave;
using Serilog;

namespace IntercomServer.ChatGpt;

/// <summary>
/// A single live ChatGPT voice conversation with one device. It bridges audio between the device
/// and a session of OpenAI's Live API (<see cref="LiveSession"/>); it does not control the device
/// (LEDs, recording, endpoints) — that is <see cref="StateManager"/>'s responsibility.
///
/// The device's microphone arrives over UDP on the shared <see cref="UdpAudioServer"/>, in the
/// device's input format. The conversation's <see cref="Microphone"/> keeps it from the
/// conversation's construction, in the device's order and through the noise gate at the
/// microphone's own rate; one pump sends it to the session once the session is up. The session
/// runs at the microphone's rate where Live takes it (<see cref="LiveSession.RateFor"/>), so an
/// intercom's microphone goes in unresampled. The model's audio, at the session's rate, is
/// resampled to the device's output format where that differs, and paced back to the device over
/// UDP via <see cref="AudioSender"/>.
///
/// The session delegates to a backend model, which runs the tools: OpenAI's hosted web search,
/// and as function tools that the bridge executes, <c>end_conversation</c>, the memory tools and
/// the MCP servers' tools, which the backend loads on demand through a tool search the bridge
/// answers. The MCP servers stay the bridge's alone.
///
/// Once the live phase is over the device is freed at once, and the conversation is closed out in
/// its session (<see cref="CloseOutAsync"/>): with the microphone muted, the backend runs the
/// close-out prompt with the same tools and the MCP lease still held, then the session closes.
/// </summary>
internal sealed class Conversation
{
    private const string EndConversationTool = "end_conversation";

    // What end_conversation is answered during the close-out, which keeps it among the tools.
    private const string CallAlreadyEnded = "Error: the call has already ended.";

    private static readonly FunctionTool EndConversation = new(
        EndConversationTool,
        "End the conversation and hang up. Call this when the user says goodbye or no longer needs assistance."
    );

    // Live has the model speak first on a developer message in the session's startup input; it
    // does not guarantee that it will.
    private const string Greeting =
        "The user has just started this conversation from the intercom. Greet them.";

    // Buffer this much of the model's audio before playback starts, to ride out the jitter of
    // OpenAI's delivery without starving the device's jitter buffer.
    private const double PrerollSeconds = 0.15;

    private static readonly ILogger Logger = Log.ForContext<Conversation>();

    private readonly ChatGptConfiguration _configuration;
    private readonly McpLease _mcpLease;
    private readonly MemoryStore _memory;
    private readonly AudioSender _audioSender;
    private readonly Action<Conversation> _onClosing;

    private readonly CancellationTokenSource _cts = new();
    private readonly IPEndPoint _deviceEndpoint;
    private readonly AudioFormat _inputFormat;
    private readonly AudioFormat _outputFormat;
    private readonly int _sessionRate;
    private readonly StreamingResampler _micResampler;
    private readonly StreamingResampler _outResampler;
    private readonly LiveAudioStream _audioOut;
    private readonly Microphone _microphone;
    private readonly HeardTurns _heard;
    private readonly SaidResponses _said;

    private readonly object _writerLock = new();
    private WaveFileWriter? _receivedWriter;
    private WaveFileWriter? _sentWriter;
    private WaveFileWriter? _micWriter;
    private WaveFileWriter? _modelInputWriter;

    // Guards _disposed and the hand-over of the session from StartAsync to DisposeResources.
    private readonly object _stateLock = new();
    private bool _disposed;
    private LiveSession? _session;

    private int _closingRaised;

    // The answers to the calls of the backend's current response, touched only by the receive
    // loop. The turn is continued once they are all sent and the response has ended.
    private readonly List<Task> _calls = new();

    // Set when the backend calls end_conversation in the live phase: the conversation ends once
    // that response has ended and its calls are answered, and the turn is not continued.
    private volatile bool _endRequested;

    // What goes on in the session, which the close-out waits to settle.
    private readonly SessionActivity _activity = new();

    // The pump that sends the microphone, once the session is up.
    private Task? _microphonePump;

    // Completed once the receive loop has stopped: the session is gone.
    private readonly TaskCompletionSource _sessionEnded =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Device Device { get; }

    /// <param name="inputFormat">The device's microphone format, mono 16-bit.</param>
    /// <param name="outputFormat">The format the device is sent, mono 16-bit.</param>
    public Conversation(
        Device device,
        AudioFormat inputFormat,
        AudioFormat outputFormat,
        ChatGptConfiguration configuration,
        McpToolRegistry mcp,
        MemoryStore memory,
        AudioSender audioSender,
        UdpAudioServer audioServer,
        Action<Conversation> onClosing
    )
    {
        Device = device;
        _configuration = configuration;
        _memory = memory;
        _audioSender = audioSender;
        _onClosing = onClosing;
        _deviceEndpoint = IPEndPoint.Parse(device.Configuration!.Endpoint!);
        _inputFormat = inputFormat;
        _outputFormat = outputFormat;
        _sessionRate = LiveSession.RateFor(inputFormat.SampleRate);
        _micResampler = new StreamingResampler(inputFormat.SampleRate, _sessionRate);
        _outResampler = new StreamingResampler(_sessionRate, outputFormat.SampleRate);
        _audioOut = new LiveAudioStream((int)(outputFormat.BytesPerSecond * PrerollSeconds));
        _heard = new HeardTurns(device.DeviceId, HeardTurns.Pause);
        _said = new SaidResponses(device.DeviceId, SaidResponses.Gap, SaidResponses.Quiet);

        // Take the MCP lease once nothing above can throw: it keeps the shared MCP connections
        // open for this conversation's whole lifetime (through close-out) and is released in
        // DisposeResources. Past this point the registry is reached only via the lease.
        _mcpLease = mcp.Lease();

        // From here on the device's microphone is kept until the session takes it.
        _microphone = new Microphone(
            audioServer,
            _deviceEndpoint,
            device.DeviceId,
            inputFormat.SampleRate,
            configuration
        );
    }

    /// <summary>
    /// Starts the conversation's Live session and bridges the device's audio to it. Returns true
    /// once it is up, and false when <see cref="End"/> ended the conversation while it started.
    /// Throws when OpenAI refuses the session or cannot be reached, and a
    /// <see cref="TimeoutException"/> when it does not start it within
    /// <see cref="ChatGptConfiguration.StartTimeoutSeconds"/>.
    /// </summary>
    public async Task<bool> StartAsync()
    {
        CancellationToken token;
        lock (_stateLock)
        {
            if (_disposed)
                return false;
            token = _cts.Token;
        }

        LiveSession session;
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            limit.CancelAfter(TimeSpan.FromSeconds(_configuration.StartTimeoutSeconds));
            try
            {
                session = await LiveSession.StartAsync(
                    _configuration.LiveUrl,
                    _configuration.ApiKey!,
                    BuildSessionOptions(),
                    limit.Token
                );
            }
            catch (Exception) when (token.IsCancellationRequested)
            {
                // Only DisposeResources cancels the token, and while the session starts only End()
                // leads there: the start was hung up.
                return false;
            }
            catch (Exception ex) when (limit.IsCancellationRequested)
            {
                // OpenAI took the start and did not answer it in time.
                throw new TimeoutException(
                    $"OpenAI did not start the Live session within {_configuration.StartTimeoutSeconds} s.",
                    ex
                );
            }
        }

        lock (_stateLock)
        {
            if (_disposed)
            {
                session.Dispose();
                return false;
            }
            _session = session;
        }

        Logger.Information(
            "OpenAI started Live session {Session} with {Device} on {Model}",
            session.Id,
            Device.DeviceId,
            session.Model
        );

        // The receive loop runs either way: the close-out of an ended conversation waits on it
        // for the session's end.
        if (Volatile.Read(ref _closingRaised) != 0)
        {
            _ = ReceiveLoop(session, token);
            return false;
        }

        CreateDebugWriters();
        _ = ReceiveLoop(session, token);
        _microphonePump = RunMicrophonePump(session, token);
        _ = RunAudioPump(token);
        return true;
    }

    /// <summary>Tears down the conversation without handing it off (used for a failed start).</summary>
    public void Dispose() => DisposeResources();

    /// <summary>
    /// Requests a graceful end of the conversation (idempotent). The live audio bridge stops and
    /// the conversation is handed off (via the closing callback), which closes its session.
    /// </summary>
    public void End() => RaiseClosing();

    // Raised exactly once, by whichever happens first: the user hanging up or the receive loop
    // stopping. Stops audio and hands the conversation off.
    private void RaiseClosing()
    {
        if (Interlocked.Exchange(ref _closingRaised, 1) != 0)
            return;

        // Stop bridging audio right away; the owner is about to free the device.
        StopAudio();
        _onClosing(this);
    }

    private void StopAudio()
    {
        _microphone.Stop();

        // Drop whatever is still buffered so playback stops abruptly instead of draining out to
        // the device after it has been reset, then end the stream.
        _audioOut.Discard();
        _audioOut.Complete();
    }

    /// <summary>
    /// Closes out the conversation once its live phase is over, then closes its session. The
    /// microphone is muted, and once the session has settled (<see cref="SettleAsync"/>) the backend
    /// is handed the close-out prompt, which it runs with the conversation as Live hands it on, the
    /// same tools and the MCP lease still held. Nothing reaches the device, which is freed. Returns
    /// once the session has closed or ended, or the token is cancelled. A no-op when there is no
    /// session or it has already ended. Called by <see cref="ConversationCloser"/> after the device
    /// is freed.
    /// </summary>
    public async Task CloseOutAsync(CancellationToken cancellationToken)
    {
        var session = _session;
        if (session == null || _sessionEnded.Task.IsCompleted)
            return;

        // The microphone's last packet goes out before Live is told to hear silence.
        if (_microphonePump is { } pump)
            await pump.WaitAsync(cancellationToken);
        await session.MuteInputAsync(cancellationToken);

        await SettleAsync(cancellationToken);
        if (_sessionEnded.Task.IsCompleted)
            return;

        Logger.Information("Handing the backend the close-out of the conversation with {Device}.", Device.DeviceId);
        _activity.Requested();
        await session.AddBackendMessageAsync(_configuration.CloseOutPrompt, cancellationToken);
        await session.ContinueAsync(cancellationToken);

        await SettleAsync(cancellationToken);
        if (_sessionEnded.Task.IsCompleted)
            return;

        await session.CloseAsync(cancellationToken);
        await _sessionEnded.Task.WaitAsync(cancellationToken);
    }

    // Returns once a whole pause has gone by with no fragment of the user's transcript and no
    // response of the backend starting or ending, and the backend has no work in hand
    // (SessionActivity), or once the session has ended.
    private async Task SettleAsync(CancellationToken cancellationToken)
    {
        long mark;
        do
        {
            mark = _activity.Mark;
            await Task.Delay(HeardTurns.Pause, cancellationToken);
        } while (!_sessionEnded.Task.IsCompleted && !_activity.SettledSince(mark));
    }

    private void DisposeResources()
    {
        LiveSession? session;
        lock (_stateLock)
        {
            if (_disposed)
                return;
            _disposed = true;
            session = _session;
        }

        _microphone.Stop();
        _audioOut.Complete();
        _heard.Dispose();
        _said.Dispose();

        _cts.Cancel();
        session?.Dispose();

        // Release the MCP lease. This conversation is the last to need it once it is being torn
        // down (the close-out, the only thing that runs after hand-over, has already finished or
        // timed out by now), so this is what lets the shared connections close.
        _mcpLease.Dispose();

        _cts.Dispose();

        lock (_writerLock)
        {
            _receivedWriter?.Dispose();
            _sentWriter?.Dispose();
            _micWriter?.Dispose();
            _modelInputWriter?.Dispose();
            _receivedWriter = null;
            _sentWriter = null;
            _micWriter = null;
            _modelInputWriter = null;
        }
    }

    private void CreateDebugWriters()
    {
        var directory = _configuration.DebugAudioDirectory;
        if (string.IsNullOrEmpty(directory))
            return;

        try
        {
            Directory.CreateDirectory(directory);

            var stamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
            var deviceId = string.Concat(
                Device.DeviceId.Select(c => char.IsLetterOrDigit(c) ? c : '_')
            );

            _receivedWriter = new WaveFileWriter(
                Path.Combine(directory, $"{stamp}_{deviceId}_received_{_sessionRate}.wav"),
                new WaveFormat(_sessionRate, 16, 1)
            );
            _sentWriter = new WaveFileWriter(
                Path.Combine(directory, $"{stamp}_{deviceId}_sent_{_outputFormat.SampleRate}.wav"),
                new WaveFormat(_outputFormat.SampleRate, 16, 1)
            );
            _micWriter = new WaveFileWriter(
                Path.Combine(directory, $"{stamp}_{deviceId}_mic_{_inputFormat.SampleRate}.wav"),
                new WaveFormat(_inputFormat.SampleRate, 16, 1)
            );
            // Exactly what we hand to the model as input audio (post-gate, at the session's rate,
            // silence included), so we can hear what OpenAI actually received and tell good gating
            // from a corrupt stream.
            _modelInputWriter = new WaveFileWriter(
                Path.Combine(directory, $"{stamp}_{deviceId}_model_input_{_sessionRate}.wav"),
                new WaveFormat(_sessionRate, 16, 1)
            );

            Logger.Information(
                "Recording ChatGPT audio for device {Device} to {Directory}",
                Device.DeviceId,
                directory
            );
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Could not start ChatGPT debug audio recording");
        }
    }

    private async Task ReceiveLoop(LiveSession session, CancellationToken token)
    {
        try
        {
            await foreach (var received in session.ReceiveAllAsync(token))
            {
                switch (received)
                {
                    case LiveOutputAudio audio:
                        OnOutputAudio(audio.Pcm);
                        break;

                    case LiveInputTranscript transcript:
                        _activity.Heard();
                        _heard.Add(transcript.Delta);
                        break;

                    case LiveOutputTranscript transcript:
                        _said.Add(transcript.Delta, transcript.StartMs, transcript.EndMs);
                        break;

                    case LiveFunctionCall call:
                        _calls.Add(AnswerCallAsync(session, call, token));
                        break;

                    case LiveToolSearch search:
                        _calls.Add(AnswerToolSearchAsync(session, search, token));
                        break;

                    case LiveWebSearch search:
                        Logger.Information(
                            "The backend searched the web for {Device}: {Query}",
                            Device.DeviceId,
                            search.Query
                        );
                        break;

                    case LiveResponseCreated:
                        _activity.Created();
                        break;

                    case LiveResponseDone done:
                        OnBackendResponseDone(session, done, token);
                        break;

                    case LiveError error:
                        Logger.Error(
                            "OpenAI Live error: {Code} {Message}",
                            error.Code,
                            error.Message
                        );
                        break;

                    case LiveClosed closed:
                        Logger.Information(
                            "OpenAI closed the Live session with {Device}: {Reason}",
                            Device.DeviceId,
                            closed.Reason
                        );
                        break;
                }
            }
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            // Conversation is ending.
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "ChatGPT receive loop failed for device {Device}", Device.DeviceId);
        }
        finally
        {
            OnReceiveLoopEnded();
        }
    }

    // Runs the backend's function call and answers it. A failing tool is answered that it failed,
    // so the backend never waits on an answer.
    private async Task AnswerCallAsync(LiveSession session, LiveFunctionCall call, CancellationToken token)
    {
        string output;
        if (call.Name == EndConversationTool && Volatile.Read(ref _closingRaised) != 0)
        {
            output = CallAlreadyEnded;
        }
        else if (call.Name == EndConversationTool)
        {
            Logger.Information("Model requested to end the conversation with {Device}.", Device.DeviceId);
            _endRequested = true;
            output = "Goodbye.";
        }
        else
        {
            Logger.Information("Model called tool {Tool} with {Arguments}", call.Name, call.Arguments);
            output = await RunToolAsync(_mcpLease, _memory, call.Name, call.Arguments, token);
        }

        await session.SubmitFunctionOutputAsync(call.CallId, output, token);
    }

    /// <summary>
    /// Runs a memory tool or an MCP server's tool, its output the answer OpenAI is sent. A failure
    /// is answered without its message, which can name an MCP server's address.
    /// </summary>
    internal static async Task<string> RunToolAsync(
        McpLease mcp,
        MemoryStore memory,
        string name,
        string arguments,
        CancellationToken token
    )
    {
        try
        {
            return memory.Handles(name)
                ? await memory.CallAsync(name, arguments, token)
                : await mcp.CallAsync(name, arguments, token);
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            Logger.Error(ex, "Tool {Tool} failed", name);
            return "The tool failed.";
        }
    }

    // Hands the backend the tools of the MCP servers its tool search names. It sees them on its
    // next response, the turn's continuation, and keeps them for the rest of the conversation.
    private async Task AnswerToolSearchAsync(LiveSession session, LiveToolSearch search, CancellationToken token)
    {
        var found = _mcpLease.Search(search.Arguments);
        if (found.Servers.Count == 0)
            Logger.Warning(
                "The backend's tool search for {Device} named no MCP server: {Arguments}",
                Device.DeviceId,
                search.Arguments
            );
        else
            Logger.Information(
                "Loading MCP server(s) {Servers} for {Device}.",
                found.Servers,
                Device.DeviceId
            );

        await session.SubmitToolSearchOutputAsync(search.CallId, found.Tools, token);
    }

    // A backend response that made calls is continued once, after it has ended and every call is
    // answered: a continuation per answer would start a response each.
    private void OnBackendResponseDone(LiveSession session, LiveResponseDone done, CancellationToken token)
    {
        if (done.Status != "completed")
            Logger.Warning(
                "The backend's response for {Device} ended {Status}: {Error}",
                Device.DeviceId,
                done.Status,
                done.Error
            );

        _activity.Completed(withCalls: _calls.Count > 0);
        if (_calls.Count == 0)
            return;

        Task[] calls = [.. _calls];
        _calls.Clear();
        _ = ContinueTurnAsync(session, calls, token);
    }

    private async Task ContinueTurnAsync(LiveSession session, Task[] calls, CancellationToken token)
    {
        try
        {
            await Task.WhenAll(calls);

            if (_endRequested)
            {
                _endRequested = false;
                _activity.Answered(continued: false);
                End();
                return;
            }

            Logger.Debug(
                "Continuing the backend's turn for {Device} after {Calls} call(s).",
                Device.DeviceId,
                calls.Length
            );
            _activity.Answered(continued: true);
            await session.ContinueAsync(token);
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            // Conversation is ending.
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "The backend's turn failed for device {Device}", Device.DeviceId);
        }
    }

    // Live streams the model's audio in real time, silence included, so what is queued for the
    // device stays near the pre-roll: a reply the model stops, as it does when the user talks
    // over it, stops at the device that much later, and a short one is pushed out by what follows.
    private void OnOutputAudio(byte[] received)
    {
        // The device is freed the moment the live phase ends, and is sent nothing after it.
        if (Volatile.Read(ref _closingRaised) != 0)
            return;

        var resampled = _outResampler.Resample(received);

        // Debug capture: the raw audio received from OpenAI and the audio we send to the device.
        lock (_writerLock)
        {
            _receivedWriter?.Write(received, 0, received.Length);
            if (resampled.Length > 0)
                _sentWriter?.Write(resampled, 0, resampled.Length);
        }

        if (resampled.Length > 0)
            _audioOut.Append(resampled);
    }

    private void OnReceiveLoopEnded()
    {
        _sessionEnded.TrySetResult();

        // The session ended: OpenAI closed it, the connection dropped, or our own teardown after a
        // graceful close. Make sure the conversation is handed off so the device is freed
        // (idempotent — a no-op when a graceful close already did it), then dispose.
        RaiseClosing();
        DisposeResources();
    }

    // Hands the microphone to the session, one packet at a time in the device's order: first what
    // was kept while the session started, then each packet as it comes, until the live phase ends.
    private async Task RunMicrophonePump(LiveSession session, CancellationToken token)
    {
        try
        {
            await foreach (var packet in _microphone.ReadAllAsync(token))
            {
                // Debug capture: the raw microphone audio as the device sent it, before the gate
                // and any resampling. Paired with the received/sent writers, this gives a basis
                // for tuning the gate threshold against the model's own (echoed) voice.
                lock (_writerLock)
                    _micWriter?.Write(packet.Received, 0, packet.Received.Length);

                if (packet.ModelInput is not { } input)
                    continue;

                var pcm = _micResampler.Resample(input);
                if (pcm.Length == 0)
                    continue;

                // Debug capture: the exact audio handed to the model, silence included.
                lock (_writerLock)
                    _modelInputWriter?.Write(pcm, 0, pcm.Length);

                await session.AppendInputAudioAsync(pcm, token);
            }
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            // Conversation is ending.
        }
        catch (Exception ex)
        {
            // The model can no longer hear the device, so the conversation ends.
            Logger.Error(ex, "ChatGPT microphone pump failed for device {Device}", Device.DeviceId);
            End();
        }
        finally
        {
            _microphone.LogSummary();
        }
    }

    private async Task RunAudioPump(CancellationToken token)
    {
        // The device's ambient sound pauses while the pump runs: from the conversation's start to
        // its end, between the replies too.
        using var interruption = _audioSender.Interrupt(Device.DeviceId);
        try
        {
            await AudioStreaming.PlayAsync(
                _audioSender,
                Device.DeviceId,
                _deviceEndpoint,
                _outputFormat,
                _audioOut,
                configuration: null,
                token
            );
        }
        catch (OperationCanceledException)
        {
            // Conversation is ending.
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "ChatGPT audio pump failed for device {Device}", Device.DeviceId);
        }
    }

    // Done per conversation so the current date/time is fresh rather than frozen at server startup.
    private LiveSessionOptions BuildSessionOptions() =>
        SessionOptions(
            _configuration,
            _sessionRate,
            new PromptValues(
                DateTime.Now.ToString("f", ResolveCulture(_configuration.Locale)),
                Device.Configuration?.Device?.Name ?? Device.DeviceId,
                _memory.RenderMemoriesList()
            ),
            BackendTools(_mcpLease, _memory)
        );

    /// <summary>
    /// What a conversation's session starts with: both models' instructions with their placeholders
    /// filled in from <paramref name="values"/>, and the backend's <paramref name="tools"/>.
    /// </summary>
    internal static LiveSessionOptions SessionOptions(
        ChatGptConfiguration configuration,
        int sessionRate,
        PromptValues values,
        IReadOnlyList<BackendTool> tools
    ) =>
        new(
            configuration.Model,
            values.FillIn(configuration.Instructions),
            sessionRate,
            configuration.Voice,
            configuration.BackendModel,
            values.FillIn(configuration.BackendInstructions),
            tools,
            Greeting
        );

    /// <summary>
    /// The backend's tools at the start: the hosted web search, <c>end_conversation</c>, the
    /// memory tools and the tool search over the MCP servers, where a server has tools.
    /// </summary>
    internal static IReadOnlyList<BackendTool> BackendTools(McpLease mcp, MemoryStore memory)
    {
        List<BackendTool> tools = [new HostedWebSearch(), EndConversation, .. memory.GetTools()];
        if (mcp.GetToolSearch() is { } search)
            tools.Add(search);
        return tools;
    }

    private static CultureInfo ResolveCulture(string? locale)
    {
        if (string.IsNullOrWhiteSpace(locale))
            return CultureInfo.CurrentCulture;

        try
        {
            return CultureInfo.GetCultureInfo(locale);
        }
        catch (CultureNotFoundException)
        {
            Logger.Warning(
                "Unknown CHATGPT_LOCALE '{Locale}'; using {Culture}.",
                locale,
                CultureInfo.CurrentCulture.Name
            );
            return CultureInfo.CurrentCulture;
        }
    }
}

/// <summary>What a conversation fills the prompts' placeholders with.</summary>
/// <param name="Now">The <c>{NOW}</c>: the date and time, in the configured locale.</param>
/// <param name="DeviceName">The <c>{DEVICE_NAME}</c>: the intercom's name.</param>
/// <param name="Memories">The <c>{MEMORIES}</c>: the list of the memories' titles.</param>
internal sealed record PromptValues(string Now, string DeviceName, string Memories)
{
    public string FillIn(string prompt) =>
        prompt.Replace("{NOW}", Now).Replace("{MEMORIES}", Memories).Replace("{DEVICE_NAME}", DeviceName);
}
