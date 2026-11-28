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
/// </summary>
internal sealed class Conversation
{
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
    /// Throws when OpenAI refuses the session or cannot be reached.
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
        try
        {
            session = await LiveSession.StartAsync(_configuration.ApiKey!, BuildSessionOptions(), token);
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            // Only DisposeResources cancels the token, and while the session starts only End()
            // leads there: the start was hung up.
            return false;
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
        _ = RunMicrophonePump(session, token);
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
    /// Ends the session once the live phase is over: asks OpenAI to close it and returns once it
    /// has, or the token is cancelled. A no-op when there is no session or it has already ended.
    /// Called by <see cref="ConversationCloser"/> after the device is freed.
    /// </summary>
    public async Task CloseOutAsync(CancellationToken cancellationToken)
    {
        var session = _session;
        if (session == null || _sessionEnded.Task.IsCompleted)
            return;

        await session.CloseAsync(cancellationToken);
        await _sessionEnded.Task.WaitAsync(cancellationToken);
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
                        _heard.Add(transcript.Delta);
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

    private LiveSessionOptions BuildSessionOptions() =>
        new(
            _configuration.Model,
            BuildInstructions(),
            _sessionRate,
            _configuration.Voice,
            _configuration.BackendModel,
            Greeting
        );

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
}
