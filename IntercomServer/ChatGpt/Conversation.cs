// The OpenAI .NET Realtime API is shipped as an experimental (evaluation) surface and
// raises OPENAI002. We knowingly depend on it; suppress the diagnostic for this file.
#pragma warning disable OPENAI002

using System.Globalization;
using System.Net;
using IntercomServer.ChatGpt.Audio;
using IntercomServer.Utils;
using IntercomServer.Utils.Audio;
using NAudio.Wave;
using OpenAI.Realtime;
using Serilog;

namespace IntercomServer.ChatGpt;

/// <summary>
/// A single live ChatGPT voice conversation with one device. It bridges audio between
/// the device and the OpenAI Realtime API; it does not control the device (LEDs,
/// recording, endpoints) — that is <see cref="StateManager"/>'s responsibility.
///
/// The device's microphone arrives over UDP on the shared <see cref="UdpAudioServer"/>, in the
/// device's input format. The conversation's <see cref="Microphone"/> keeps it from the
/// conversation's construction, in the device's order and through the noise gate at the
/// microphone's own rate; one pump resamples it to 24 kHz and sends it to OpenAI once the session
/// is up. The model's audio is resampled from 24 kHz to the device's output format and sent back
/// to the device over UDP via <see cref="AudioSender"/>.
/// </summary>
internal sealed class Conversation
{
    private const string EndConversationTool = "end_conversation";
    private const int OpenAiSampleRate = 24000;

    // Buffer this much of the model's audio before playback starts, to ride out OpenAI's
    // bursty delivery without starving the device's jitter buffer at the start of a reply.
    private const double PrerollSeconds = 0.15;

    private static readonly ILogger Logger = Log.ForContext<Conversation>();

    private readonly ChatGptConfiguration _configuration;
    private readonly McpLease _mcpLease;
    private readonly WebSearchTool _webSearch;
    private readonly MemoryStore _memory;
    private readonly AudioSender _audioSender;
    private readonly Action<Conversation> _onClosing;

    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly IPEndPoint _deviceEndpoint;
    private readonly AudioFormat _inputFormat;
    private readonly AudioFormat _outputFormat;
    private readonly StreamingResampler _micResampler;
    private readonly StreamingResampler _outResampler;
    private readonly LiveAudioStream _audioOut;
    private readonly Microphone _microphone;

    private readonly object _writerLock = new();
    private WaveFileWriter? _receivedWriter;
    private WaveFileWriter? _sentWriter;
    private WaveFileWriter? _micWriter;
    private WaveFileWriter? _modelInputWriter;

    private RealtimeSessionClient? _session;

    // Names of the MCP servers whose tools have been loaded into the live session via a
    // use_<server> selector call. Starts empty (only the selectors are exposed) and grows as the
    // model asks for servers. Touched only from the receive loop (and once at startup, before it
    // begins consuming), so it needs no locking.
    private readonly HashSet<string> _enabledServers = new();

    // The system prompt, resolved once at session start. Cached so re-issuing the session
    // configuration to add tools (EnableServerAsync) does not re-substitute {NOW}/{MEMORIES}.
    private string _instructions = "";

    // Lifecycle: Active while bridging audio, Closing during the final close-out turn,
    // Disposed once torn down. Guarded by _stateLock.
    private enum State
    {
        Active,
        Closing,
        Disposed,
    }

    private readonly object _stateLock = new();
    private State _state = State.Active;
    private int _closingRaised;

    // Set once the receive loop has stopped, so a hand-off close knows the session is already
    // gone and there is nothing left to close out through.
    private volatile bool _receiveLoopEnded;

    // Close-out bookkeeping. _closingOut is set while the close-out turn runs; _closeOutResponseIds
    // collects the responses created during it (touched only from the receive loop) so we can
    // tell its completion apart from a reply we cancelled on the way in.
    private volatile bool _closingOut;
    private readonly HashSet<string> _closeOutResponseIds = new();
    private readonly TaskCompletionSource _closeOutCompleted =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Set when the model calls end_conversation, so the turn that did so isn't continued.
    private volatile bool _endRequested;

    public Device Device { get; }

    /// <param name="inputFormat">The device's microphone format, mono 16-bit.</param>
    /// <param name="outputFormat">The format the device is sent, mono 16-bit.</param>
    public Conversation(
        Device device,
        AudioFormat inputFormat,
        AudioFormat outputFormat,
        ChatGptConfiguration configuration,
        McpToolRegistry mcp,
        WebSearchTool webSearch,
        MemoryStore memory,
        AudioSender audioSender,
        UdpAudioServer audioServer,
        Action<Conversation> onClosing
    )
    {
        Device = device;
        _configuration = configuration;
        _webSearch = webSearch;
        _memory = memory;
        _audioSender = audioSender;
        _onClosing = onClosing;
        _deviceEndpoint = IPEndPoint.Parse(device.Configuration!.Endpoint!);
        _inputFormat = inputFormat;
        _outputFormat = outputFormat;
        _micResampler = new StreamingResampler(inputFormat.SampleRate, OpenAiSampleRate);
        _outResampler = new StreamingResampler(OpenAiSampleRate, outputFormat.SampleRate);
        _audioOut = new LiveAudioStream((int)(outputFormat.BytesPerSecond * PrerollSeconds));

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

    public async Task StartAsync()
    {
        var realtimeClient = new RealtimeClient(_configuration.ApiKey!);
        var session = await realtimeClient.StartConversationSessionAsync(
            _configuration.Model,
            cancellationToken: _cts.Token
        );
        _session = session;
        _instructions = BuildInstructions();

        CreateDebugWriters();

        await SendGuardedAsync(
            () => session.ConfigureConversationSessionAsync(BuildSessionOptions(), _cts.Token)
        );

        // Greet first so the device user hears something immediately.
        await SendGuardedAsync(() => session.StartResponseAsync(_cts.Token));

        _ = RunMicrophonePump(session);

        // Pace the model's audio out to the device in real time. The device's jitter buffer
        // is small and is overrun (garbled) if we forward OpenAI's faster-than-real-time
        // stream as-is; AudioStreaming is the same pacing the ring/doorbell playback uses.
        _ = RunAudioPump();

        // Only start consuming updates once setup succeeded, so a failed start never
        // raises the "ended" callback.
        _ = ReceiveLoop(session, _cts.Token);
    }

    /// <summary>Tears down the conversation without handing it off (used for a failed start).</summary>
    public void Dispose() => DisposeResources();

    /// <summary>
    /// Requests a graceful end of the conversation (idempotent). The live audio bridge stops and
    /// the conversation is handed off (via the closing callback) so the model can be given one
    /// final, audio-free turn to persist memory before the session is disposed.
    /// </summary>
    public void End() => RaiseClosing();

    // Raised exactly once, by whichever happens first: the user hanging up, the model ending the
    // conversation, or the receive loop stopping. Stops audio and hands the conversation off.
    private void RaiseClosing()
    {
        if (Interlocked.Exchange(ref _closingRaised, 1) != 0)
            return;

        // Stop bridging audio right away; the close-out turn is text-only and the owner is about
        // to free the device.
        StopAudio();
        _onClosing(this);
    }

    private void StopAudio()
    {
        _microphone.Stop();

        // Drop whatever is still buffered so playback stops abruptly (as on barge-in) instead of
        // draining out to the device after it has been reset, then end the stream.
        _audioOut.Discard();
        _audioOut.Complete();
    }

    /// <summary>
    /// Runs the final, audio-free close-out turn: the model is handed the free-form close-out
    /// prompt (which by default persists memory) with its memory tools available, returning once
    /// that turn completes (or is cancelled). A no-op when the session is already gone (e.g. the
    /// socket dropped). Called by <see cref="ConversationCloser"/> after the device is freed.
    /// </summary>
    public async Task CloseOutAsync(CancellationToken cancellationToken)
    {
        var session = _session;
        if (session == null || _receiveLoopEnded)
            return;

        lock (_stateLock)
        {
            if (_state != State.Active)
                return;
            _state = State.Closing;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _cts.Token
        );
        var token = linked.Token;

        _closingOut = true;

        // Cancel a half-finished reply (if any) so we can run our own close-out turn, then hand the
        // model the close-out prompt with only the memory tools — no audio, and no MCP, whose
        // connections are released the moment the conversation is handed over.
        await TryCancelResponseAsync(session, token);

        await SendGuardedAsync(
            () =>
                session.AddItemAsync(
                    RealtimeItem.CreateSystemMessageItem(_configuration.CloseOutPrompt),
                    token
                )
        );
        await SendGuardedAsync(() => session.StartResponseAsync(BuildCloseOutOptions(), token));

        await _closeOutCompleted.Task.WaitAsync(token);
    }

    private async Task TryCancelResponseAsync(
        RealtimeSessionClient session,
        CancellationToken token
    )
    {
        try
        {
            await SendGuardedAsync(() => session.CancelResponseAsync(token));
        }
        catch (Exception ex)
        {
            // Usually there is simply no active response to cancel; that is fine.
            Logger.Debug(
                ex,
                "No in-flight response to cancel while closing {Device}",
                Device.DeviceId
            );
        }
    }

    // The close-out turn differs from a live turn only in being text-only (no spoken reply, which
    // also avoids paying for audio output the freed device would never hear). It deliberately does
    // NOT set its own tool list: leaving Tools unset makes the response inherit the session's
    // current tools, so no tool schemas are re-sent (keeping token use down) and the model keeps
    // whatever servers it had loaded. The MCP lease is still held, so it can load another server
    // (use_<server>) and finish a deferred request after hang-up — e.g. actually send the email the
    // user asked for on their way out. end_conversation stays available too; see HandleFunctionCall.
    private RealtimeResponseOptions BuildCloseOutOptions()
    {
        var options = new RealtimeResponseOptions();
        options.OutputModalities.Add(RealtimeOutputModality.Text);
        return options;
    }

    private void DisposeResources()
    {
        lock (_stateLock)
        {
            if (_state == State.Disposed)
                return;
            _state = State.Disposed;
        }

        _microphone.Stop();
        _audioOut.Complete();

        try
        {
            _cts.Cancel();
        }
        catch
        {
            // Ignore.
        }

        try
        {
            _session?.Dispose();
        }
        catch
        {
            // Ignore.
        }

        // Release the MCP lease. This conversation is the last to need it once it is being torn
        // down (the close-out turn, the only thing that runs after hand-over, has already finished
        // or timed out by now), so this is what lets the shared connections close.
        _mcpLease.Dispose();

        _cts.Dispose();

        lock (_writerLock)
        {
            try
            {
                _receivedWriter?.Dispose();
                _sentWriter?.Dispose();
                _micWriter?.Dispose();
                _modelInputWriter?.Dispose();
            }
            catch
            {
                // Ignore.
            }
            finally
            {
                _receivedWriter = null;
                _sentWriter = null;
                _micWriter = null;
                _modelInputWriter = null;
            }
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
                Path.Combine(directory, $"{stamp}_{deviceId}_received_{OpenAiSampleRate}.wav"),
                new WaveFormat(OpenAiSampleRate, 16, 1)
            );
            _sentWriter = new WaveFileWriter(
                Path.Combine(directory, $"{stamp}_{deviceId}_sent_{_outputFormat.SampleRate}.wav"),
                new WaveFormat(_outputFormat.SampleRate, 16, 1)
            );
            _micWriter = new WaveFileWriter(
                Path.Combine(directory, $"{stamp}_{deviceId}_mic_{_inputFormat.SampleRate}.wav"),
                new WaveFormat(_inputFormat.SampleRate, 16, 1)
            );
            // Exactly what we hand to the model as input audio (post-gate, post-resample, silence
            // included), so we can hear what OpenAI actually received and tell good gating from a
            // corrupt stream.
            _modelInputWriter = new WaveFileWriter(
                Path.Combine(directory, $"{stamp}_{deviceId}_model_input_{OpenAiSampleRate}.wav"),
                new WaveFormat(OpenAiSampleRate, 16, 1)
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

    private async Task ReceiveLoop(
        RealtimeSessionClient session,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await foreach (var update in session.ReceiveUpdatesAsync(cancellationToken))
            {
                switch (update)
                {
                    case RealtimeServerUpdateResponseOutputAudioDelta audio:
                        var received = audio.Delta.ToArray();
                        var resampled = _outResampler.Resample(received);

                        // Debug capture: the raw audio received from OpenAI and the
                        // resampled audio we send to the device.
                        lock (_writerLock)
                        {
                            _receivedWriter?.Write(received, 0, received.Length);
                            if (resampled.Length > 0)
                                _sentWriter?.Write(resampled, 0, resampled.Length);
                        }

                        if (resampled.Length > 0)
                            _audioOut.Append(resampled);
                        break;

                    case RealtimeServerUpdateResponseOutputAudioDone:
                        // The model finished this reply's audio; release any sub-pre-roll
                        // remainder so a short reply still plays out promptly.
                        _audioOut.Release();
                        break;

                    case RealtimeServerUpdateResponseFunctionCallArgumentsDone functionCall:
                        await HandleFunctionCall(session, functionCall, cancellationToken);
                        break;

                    case RealtimeServerUpdateResponseCreated created
                        when _closingOut && created.Response?.Id is { Length: > 0 } createdId:
                        // Track the responses belonging to the close-out turn so we can recognise
                        // its completion (and ignore a reply we cancelled on the way in).
                        _closeOutResponseIds.Add(createdId);
                        break;

                    case RealtimeServerUpdateResponseDone done:
                        await HandleResponseDone(session, done, cancellationToken);
                        break;

                    case RealtimeServerUpdateInputAudioBufferSpeechStarted:
                        // The user started speaking. Server VAD (interrupt_response) cancels
                        // any in-flight model response; drop the audio we have buffered so the
                        // assistant stops promptly instead of talking over the user.
                        _audioOut.Discard();
                        break;

                    case RealtimeServerUpdateError error:
                        Logger.Error(
                            "OpenAI realtime error: {Code} {Message}",
                            error.Error?.Code,
                            error.Error?.Message
                        );
                        break;
                }
            }
        }
        catch (OperationCanceledException)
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

    private void OnReceiveLoopEnded()
    {
        _receiveLoopEnded = true;

        // Unblock a close-out turn that will never complete now the stream has stopped.
        _closeOutCompleted.TrySetResult();

        // The update stream stopped: server hang-up, network error, or our own teardown after a
        // graceful close. Make sure the conversation is handed off so the device is freed
        // (idempotent — a no-op when a graceful close already did it), then dispose.
        RaiseClosing();
        DisposeResources();
    }

    private async Task HandleFunctionCall(
        RealtimeSessionClient session,
        RealtimeServerUpdateResponseFunctionCallArgumentsDone functionCall,
        CancellationToken cancellationToken
    )
    {
        var name = functionCall.FunctionName;

        if (name == EndConversationTool)
        {
            if (_closingOut)
            {
                // We are already closing out, so there is nothing left to end. Rather than dropping
                // end_conversation from the close-out turn (which would mutate the tool set and
                // re-cost tokens), keep it and just report the error; the close-out turn continues.
                await SendGuardedAsync(
                    () =>
                        session.AddItemAsync(
                            new RealtimeFunctionCallOutputItem(
                                functionCall.CallId,
                                "Error: the call has already ended."
                            ),
                            cancellationToken
                        )
                );
                return;
            }

            Logger.Information(
                "Model requested to end the conversation with {Device}.",
                Device.DeviceId
            );
            await SendGuardedAsync(
                () =>
                    session.AddItemAsync(
                        new RealtimeFunctionCallOutputItem(functionCall.CallId, "Goodbye."),
                        cancellationToken
                    )
            );
            _endRequested = true;
            End();
            return;
        }

        if (_mcpLease.TryResolveSelector(name, out var serverName))
        {
            string selectorOutput;
            if (_enabledServers.Contains(serverName))
            {
                selectorOutput = $"The '{serverName}' tools are already loaded.";
            }
            else
            {
                Logger.Information(
                    "Loading MCP server {Server} for {Device} (selector {Tool}).",
                    serverName,
                    Device.DeviceId,
                    name
                );
                await EnableServerAsync(serverName, cancellationToken);
                selectorOutput =
                    $"Loaded the '{serverName}' tools. They are now available — call the one you need.";
            }

            await SendGuardedAsync(
                () =>
                    session.AddItemAsync(
                        new RealtimeFunctionCallOutputItem(functionCall.CallId, selectorOutput),
                        cancellationToken
                    )
            );
            return;
        }

        var arguments = functionCall.FunctionArguments?.ToString() ?? "{}";
        Logger.Information("Model called tool {Tool} with {Arguments}", name, arguments);

        string output;
        try
        {
            if (_memory.Handles(name))
                output = await _memory.CallAsync(name, arguments, cancellationToken);
            else if (name == WebSearchTool.ToolName)
                output = await _webSearch.SearchAsync(arguments, cancellationToken);
            else
                output = await _mcpLease.CallAsync(name, arguments, cancellationToken);
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Tool {Tool} failed", name);
            output = $"The tool failed: {ex.Message}";
        }

        await SendGuardedAsync(
            () =>
                session.AddItemAsync(
                    new RealtimeFunctionCallOutputItem(functionCall.CallId, output),
                    cancellationToken
                )
        );

        // The turn is continued once, from HandleResponseDone, after the response that emitted the
        // call(s) completes — not here. Doing it per tool output makes parallel tool calls each
        // start a response, and all but the first fail with conversation_already_has_active_response.
    }

    // Runs when any response completes. A response that emitted function calls has had all its tool
    // outputs submitted by now (during the preceding ArgumentsDone events), so we continue the turn
    // with exactly one response — close-out-aware, and skipped when the model asked to hang up.
    // Also detects completion of the close-out turn.
    private async Task HandleResponseDone(
        RealtimeSessionClient session,
        RealtimeServerUpdateResponseDone done,
        CancellationToken cancellationToken
    )
    {
        var hadFunctionCall =
            done.Response?.OutputItems.Any(item => item is RealtimeFunctionCallItem) == true;

        if (hadFunctionCall && !_endRequested)
        {
            // Continue the turn. During the close-out turn, keep continuations text-only and
            // limited to the memory tools (BuildCloseOutOptions) instead of the spoken default.
            await SendGuardedAsync(
                () =>
                    _closingOut
                        ? session.StartResponseAsync(BuildCloseOutOptions(), cancellationToken)
                        : session.StartResponseAsync(cancellationToken)
            );
            return;
        }

        // A close-out response that finished without making another tool call means the close-out
        // turn is done.
        if (
            _closingOut
            && done.Response?.Id is { Length: > 0 } doneId
            && _closeOutResponseIds.Contains(doneId)
        )
            _closeOutCompleted.TrySetResult();
    }

    // Hands the microphone to the session, one packet at a time in the device's order: first what
    // was kept while the session started, then each packet as it comes, until the live phase ends.
    private async Task RunMicrophonePump(RealtimeSessionClient session)
    {
        var token = _cts.Token;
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

                var pcm24 = _micResampler.Resample(input);
                if (pcm24.Length == 0)
                    continue;

                // Debug capture: the exact audio handed to the model, silence included.
                lock (_writerLock)
                    _modelInputWriter?.Write(pcm24, 0, pcm24.Length);

                await SendGuardedAsync(
                    () => session.SendInputAudioAsync(BinaryData.FromBytes(pcm24), token)
                );
            }
        }
        catch (OperationCanceledException)
        {
            // Conversation is ending.
        }
        catch (ObjectDisposedException)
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

    private async Task RunAudioPump()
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
                _cts.Token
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

    // Substitutes dynamic placeholders in the instructions. Done per conversation so the
    // current date/time is fresh rather than frozen at server startup.
    private string BuildInstructions()
    {
        var culture = ResolveCulture(_configuration.Locale);
        var now = DateTime.Now.ToString("f", culture);
        var deviceName = Device.Configuration?.Device?.Name ?? Device.DeviceId;

        return _configuration
            .Instructions.Replace("{NOW}", now)
            .Replace("{MEMORIES}", _memory.RenderMemoriesList())
            .Replace("{DEVICE_NAME}", deviceName);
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

    private RealtimeConversationSessionOptions BuildSessionOptions()
    {
        var options = new RealtimeConversationSessionOptions
        {
            Instructions = _instructions,
            AudioOptions = new RealtimeConversationSessionAudioOptions
            {
                InputAudioOptions = new RealtimeConversationSessionInputAudioOptions
                {
                    AudioFormat = new RealtimePcmAudioFormat(),
                    TurnDetection = new RealtimeServerVadTurnDetection
                    {
                        CreateResponseEnabled = true,
                        InterruptResponseEnabled = true,
                    },
                },
                OutputAudioOptions = new RealtimeConversationSessionOutputAudioOptions
                {
                    AudioFormat = new RealtimePcmAudioFormat(),
                    Voice = _configuration.Voice,
                },
            },
        };

        options.OutputModalities.Add(RealtimeOutputModality.Audio);

        AddTools(options);

        return options;
    }

    // Populates the session's tool list: the always-present tools plus one use_<server> selector
    // per MCP server, plus the actual tools of any server already loaded this conversation. MCP
    // tools are loaded on demand (see EnableServerAsync) to keep the baseline context small.
    private void AddTools(RealtimeConversationSessionOptions options)
    {
        foreach (var tool in _mcpLease.GetServerSelectorTools())
            options.Tools.Add(tool);

        foreach (var server in _enabledServers)
        foreach (var tool in _mcpLease.GetServerTools(server))
            options.Tools.Add(tool);

        foreach (var tool in _memory.GetRealtimeTools())
            options.Tools.Add(tool);

        options.Tools.Add(BuildWebSearchTool());
        options.Tools.Add(BuildEndConversationTool());
    }

    // Loads a server's tools into the live session in response to a use_<server> selector call, by
    // re-issuing the session configuration (a session.update) with the now-larger tool set. The
    // model sees the new tools on its next response — driven by the turn continuation in
    // HandleResponseDone after the calling response completes. This works during close-out too: the
    // close-out responses inherit the session tools, so a server loaded then becomes callable.
    private async Task EnableServerAsync(string serverName, CancellationToken cancellationToken)
    {
        _enabledServers.Add(serverName);

        var session = _session;
        if (session != null)
            await SendGuardedAsync(
                () => session.ConfigureConversationSessionAsync(BuildSessionOptions(), cancellationToken)
            );
    }

    private static RealtimeFunctionTool BuildWebSearchTool() =>
        new(WebSearchTool.ToolName)
        {
            FunctionDescription =
                "Search the web for current or factual information and return a concise answer. "
                + "Use this for recent events, or anything you are unsure about.",
            FunctionParameters = BinaryData.FromString(
                """{"type":"object","properties":{"query":{"type":"string","description":"What to search the web for."}},"required":["query"],"additionalProperties":false}"""
            ),
        };

    private static RealtimeFunctionTool BuildEndConversationTool() =>
        new(EndConversationTool)
        {
            FunctionDescription =
                "End the conversation and hang up. Call this when the user says goodbye "
                + "or no longer needs assistance.",
            FunctionParameters = BinaryData.FromString(
                """{"type":"object","properties":{},"additionalProperties":false}"""
            ),
        };

    private async Task SendGuardedAsync(Func<Task> action)
    {
        await _sendLock.WaitAsync();
        try
        {
            await action();
        }
        finally
        {
            _sendLock.Release();
        }
    }
}
