using System.Diagnostics;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using IntercomServer.Utils;
using IntercomServer.Utils.Audio;
using IntercomServer.Utils.Audio.Calibration;
using IntercomTestWeb.Models;
using Serilog;

namespace IntercomTestWeb.Services;

// One Calibrate run on one intercom (CalibrationService starts it, after its checks):
//
//  1. The measurement config: the device's own audio_config with the raw microphone (no AEC, NS or
//     AGC), both auto volumes off and the notch off (0 dB). The first of those restarts it; the run
//     waits for its state to report that config, online, then lets it settle.
//  2. The volume at 0.8, confirmed in its state. The firmware keeps the volume in NVS, so it also
//     survives the restore's restart; it is set after the first restart and restored before the
//     second, and the state after that restart confirms it.
//  3. The recording: the borrowed port added as an endpoint, the recording on, then the sweeps,
//     paced as IntercomServer paces a stream, and 2 s more of the microphone.
//  4. The analysis, saved with the recording and the stream under $DATA_DIR/calibrations/.
//  5. The restore, always, after a failure or a cancel as well: the recording off and the endpoint
//     removed, the volume, and the audio_config exactly as read at the start, which restarts the
//     intercom again. A restore it cannot confirm fails the run.
//
// Every push is followed by the device's own report of it in its state. An audio_config push
// counts only on a state that arrives after it: while the device restarts, the broker still holds
// its last state, online and with the config of before. A push sent while the device restarts is
// lost, so it is repeated on a fresh state that is online with another config, and every 10 s while
// the state says online; a repeat of what the device has is applied without a restart, and
// answered with its state.
//
// IntercomServer, on the same broker, sends an idle intercom nothing on its state changes, its
// restart or its recording. It does switch an intercom's recording off when a call or a
// conversation on it ends, and switching it on again restarts its packet counter. So while the
// microphone is recorded, the run fails on the recording going off, the device going offline, its
// packets stopping, or their counter starting over, rather than re-asserting and analysing a
// broken recording.
internal sealed partial class CalibrationRun
{
    private static readonly ILogger Logger = Log.ForContext<CalibrationRun>();

    private const double MeasurementVolume = 0.8;
    // What the firmware holds for a notch the device does not report (Device.cpp's defaults).
    private const double DefaultNotchHz = 223;
    private const double DefaultNotchQ = 6;

    private static readonly SweepPlan Plan = SweepPlan.Default;
    private static readonly TimeSpan RestartTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan RepushInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan FreshRepushInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan VolumeTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan VolumeRepushInterval = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan FirstPacketTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MicrophoneStall = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan Tail = TimeSpan.FromSeconds(2);
    private static readonly long MaxRecordingSamples = Plan.SampleRate * 600L;

    private const string MeasurementConfigNote =
        "The intercom may still be in its measurement configuration: the raw microphone, "
        + "both auto volumes and the notch off, and the volume at 0.8.";

    [GeneratedRegex(@"^\d{1,3}(\.\d{1,3}){3}:\d{1,5}$")]
    private static partial Regex LiteralIPv4Endpoint();

    // The firmware aborts (ESP_ERROR_CHECK) on an endpoint it cannot parse: only "a.b.c.d:port" goes.
    public static string? LiteralEndpoint(IPEndPoint endpoint) =>
        $"{endpoint.Address}:{endpoint.Port}" is var text && LiteralIPv4Endpoint().IsMatch(text) ? text : null;

    private readonly CalibrationService _service;
    private readonly DeviceRegistry _registry;
    private readonly MqttControlService _mqtt;
    private readonly SimUdpEndpoints _udpEndpoints;
    private readonly IPEndPoint _deviceEndpoint;
    private readonly UdpAudioServer _udp;
    private readonly int _port;
    private readonly string _listen;
    private readonly AudioConfiguration _original;
    private readonly AudioConfiguration _measurement;
    private readonly double _originalVolume;
    private readonly CancellationToken _stopping;
    private readonly CancellationTokenSource _cancel = new();
    private readonly TaskCompletionSource _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly DateTime _started = DateTime.UtcNow;
    private readonly string _directory;

    private string _step = "Starting";
    private ResonanceResult? _result;
    private MicStream? _microphone;
    private int _datagramsSent;
    private int _stalls;

    // What the run changed, so the restore undoes that and no more.
    private bool _configPushed;
    private bool _volumeSet;
    private bool _endpointAdded;
    private bool _recordingOn;

    public CalibrationRun(
        CalibrationService service,
        DeviceRegistry registry,
        MqttControlService mqtt,
        SimUdpEndpoints udpEndpoints,
        DataPaths paths,
        string deviceId,
        IPEndPoint deviceEndpoint,
        UdpAudioServer udp,
        int port,
        IPEndPoint listen,
        AudioConfiguration original,
        double originalVolume,
        CancellationToken stopping
    )
    {
        _service = service;
        _registry = registry;
        _mqtt = mqtt;
        _udpEndpoints = udpEndpoints;
        DeviceId = deviceId;
        _deviceEndpoint = deviceEndpoint;
        _udp = udp;
        _port = port;
        _listen = LiteralEndpoint(listen) ?? throw new ArgumentException($"{listen} is no literal IPv4 endpoint", nameof(listen));
        _original = original;
        _originalVolume = originalVolume;
        _stopping = stopping;

        _measurement = original with
        {
            EnableAudioProcessing = false,
            PlaybackAutoVolumeEnabled = false,
            RecordingAutoVolumeEnabled = false,
            PlaybackNotchHz = original.PlaybackNotchHz ?? DefaultNotchHz,
            PlaybackNotchDb = 0,
            PlaybackNotchQ = original.PlaybackNotchQ ?? DefaultNotchQ,
        };

        var name = string.Concat(deviceId.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        _directory = Path.Combine(
            paths.DataDir,
            "calibrations",
            $"{_started:yyyyMMdd'T'HHmmss'Z'}-{name}"
        );
    }

    public string DeviceId { get; }

    // Ends once the run has restored and published its last status.
    public Task Completion => _completion.Task;

    public void Cancel() => _ = _cancel.CancelAsync();

    // Publishes the first status and starts the run in the background.
    public CalibrationStatus Start()
    {
        var status = Status(CalibrationStatus.Running, null, false);
        _service.Publish(DeviceId, status);

        _ = Task.Run(RunAsync);

        return status;
    }

    private async Task RunAsync()
    {
        try
        {
            string? error = null;
            var cancelled = false;

            try
            {
                await MeasureAsync(_cancel.Token);
            }
            catch (OperationCanceledException) when (_cancel.IsCancellationRequested)
            {
                cancelled = true;
                Logger.Information("Calibrate on {Device} was cancelled while: {Step}", DeviceId, _step);
            }
            catch (CalibrationFailedException ex)
            {
                error = ex.Message;
                Logger.Warning("Calibrate on {Device} failed while {Step}: {Error}", DeviceId, _step, error);
            }
            catch (Exception ex)
            {
                error = $"The run failed unexpectedly while: {_step}. {Sentence(ex.Message)}";
                Logger.Error(ex, "Calibrate on {Device} failed unexpectedly", DeviceId);
            }

            var problems = await RestoreAsync();
            var status = Final(cancelled, error, problems);

            Logger.Information(
                "Calibrate on {Device} ended {State}, proposing {Proposal}: {Error}",
                DeviceId,
                status.State,
                Proposal(_result),
                status.Error ?? status.Step
            );

            await CalibrationFiles.WriteRunAsync(_directory, Record(status));

            _udpEndpoints.Release(_udp, _port);
            _service.Finish(this, status);
        }
        catch (Exception ex)
        {
            // Not reached but by a bug: the gate must still open.
            Logger.Error(ex, "Calibrate on {Device} could not finish", DeviceId);
            _udpEndpoints.Release(_udp, _port);
            _service.Finish(
                this,
                new CalibrationStatus(
                    CalibrationStatus.Failed,
                    "Could not confirm the restore",
                    $"The run broke off: {Sentence(ex.Message)} {MeasurementConfigNote}",
                    false,
                    _result
                )
            );
        }
        finally
        {
            _completion.TrySetResult();
        }
    }

    private async Task MeasureAsync(CancellationToken cancellationToken)
    {
        Step(
            Restarts(_original, _measurement)
                ? "Restarting the intercom with its raw microphone"
                : "Switching the intercom to its raw microphone"
        );
        _configPushed = true;
        if (await ApplyAudioConfigAsync(_measurement, cancellationToken) == null)
        {
            throw new CalibrationFailedException(
                $"The intercom did not report its measurement configuration, online, within {RestartTimeout.TotalSeconds:0} s."
            );
        }

        Step("Letting the intercom settle");
        await Task.Delay(Settle, cancellationToken);

        Step($"Setting the volume to {MeasurementVolume:0.0#}");
        _volumeSet = !SameVolume(_originalVolume, MeasurementVolume);
        if (!await SetVolumeAsync(MeasurementVolume, cancellationToken))
        {
            throw new CalibrationFailedException(
                $"The intercom did not report its volume at {MeasurementVolume:0.0#} within {VolumeTimeout.TotalSeconds:0} s."
            );
        }

        var stream = ResonanceCalibration.BuildStream(Plan);
        var microphone = await RecordAsync(stream, cancellationToken);
        _microphone = microphone;

        Logger.Information(
            "Calibrate on {Device}: {Samples} samples of microphone, {Missing} packets missing, "
                + "packets of {PacketBytes} bytes ({PayloadSizes}, {OffPattern} off that pattern); "
                + "{Sent} datagrams sent, {Stalls} stalls",
            DeviceId,
            microphone.Samples.Length,
            microphone.Missing,
            microphone.PacketBytes,
            microphone.PayloadSizes,
            microphone.OffPattern,
            _datagramsSent,
            _stalls
        );

        await CalibrationFiles.WriteAudioAsync(_directory, microphone.Samples, stream, Plan.SampleRate);

        Step("Analysing the recording");
        var result = await Task.Run(
            () => ResonanceCalibration.Analyze(Plan, microphone.Samples),
            cancellationToken
        );
        _result = result;
        Step("Analysed the recording");

        await CalibrationFiles.WriteResultAsync(_directory, result);

        // A measurement that worked proposes a notch, or the notch off (0 dB) where no peak stands
        // out; then the resonance's frequency is null. A failed one has its error and no notch.
        if (result.Error != null || result.Failure != null || result.NotchDb == null)
            throw new CalibrationFailedException(Sentence(result.Error ?? "The analysis proposed no notch"));

        Logger.Information("Calibrate on {Device} proposes {Proposal}", DeviceId, Proposal(result));
    }

    // The analysis's proposal, for the log.
    private static string Proposal(ResonanceResult? result) =>
        result switch
        {
            null => "nothing: no analysis",
            { NotchDb: null } => "nothing: the measurement failed",
            { NotchDb: 0 } => $"the notch off: no peak stands out (prominence {result.ProminenceDb:0.0} dB)",
            _ =>
                $"a notch at {result.NotchHz:0} Hz, {result.NotchDb:0.0} dB, Q {result.NotchQ:0.0}"
                    + $" (peak {result.FrequencyHz:0.0} Hz, prominence {result.ProminenceDb:0.0} dB)",
        };

    // Records the microphone while the stream plays, and 2 s after; answers the recording.
    private async Task<MicStream> RecordAsync(short[] stream, CancellationToken cancellationToken)
    {
        var assembler = new MicStreamAssembler();
        var firstPacket = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long lastPacket = 0;

        void OnData(object? sender, UdpAudioDataEventArgs e)
        {
            assembler.Add(e.Data);
            Interlocked.Exchange(ref lastPacket, Stopwatch.GetTimestamp());
            firstPacket.TrySetResult();
        }

        // What breaks the recording from outside, seen in the device's state.
        using var interrupted = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        string? interruption = null;
        var recording = false;

        void OnStateChanged(string id, DeviceState? state)
        {
            if (!string.Equals(id, DeviceId, StringComparison.OrdinalIgnoreCase))
                return;

            string? reason = null;
            if (state == null)
                reason = "The intercom left the bus while its microphone was recorded.";
            else if (state.Online != true)
                reason = "The intercom went offline while its microphone was recorded.";
            else if (state.Recording == true)
                recording = true;
            else if (state.Recording == false && recording)
            {
                reason =
                    "Something switched the intercom's recording off while it was recorded. "
                    + "IntercomServer does so when a call or a conversation on it ends.";
            }

            if (reason != null && Interlocked.CompareExchange(ref interruption, reason, null) == null)
            {
                // Not on the MQTT client's thread: the run's continuations would run there.
                try
                {
                    _ = interrupted.CancelAsync();
                }
                catch (ObjectDisposedException)
                {
                    // The recording is over.
                }
            }
        }

        var token = interrupted.Token;
        _udp.Data += OnData;
        _registry.StateChanged += OnStateChanged;
        try
        {
            Step("Waiting for the intercom's microphone");
            _endpointAdded = true;
            await _mqtt.AddEndpointAsync(DeviceId, _listen);
            _recordingOn = true;
            await _mqtt.SetRecordingAsync(DeviceId, true);

            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                timeout.CancelAfter(FirstPacketTimeout);
                try
                {
                    await firstPacket.Task.WaitAsync(timeout.Token);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    throw new CalibrationFailedException(
                        $"No microphone audio reached {_listen} within {FirstPacketTimeout.TotalSeconds:0} s of "
                            + "switching the intercom's recording on. The intercom sends it there: check that "
                            + "the LAN reaches that address and UDP port."
                    );
                }
            }

            Step("Playing the sweeps");
            var datagrams = StreamPacer.Frame(stream, Plan.SampleRate * (int)StreamPacer.DatagramLength.TotalMilliseconds / 1000);
            var pacer = new StreamPacer();
            var clock = Stopwatch.StartNew();
            for (var index = 0; index < datagrams.Length; index++)
            {
                CheckMicrophone(assembler, Interlocked.Read(ref lastPacket));

                var delay = pacer.DelayBefore(index, clock.Elapsed);
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay, token);

                _udp.Send(_deviceEndpoint, datagrams[index]);
                _datagramsSent = index + 1;
            }
            _stalls = pacer.Stalls;

            Step("Recording the end of the sweeps");
            var end = clock.Elapsed + Tail;
            while (clock.Elapsed < end)
            {
                CheckMicrophone(assembler, Interlocked.Read(ref lastPacket));
                await Task.Delay(TimeSpan.FromMilliseconds(100), token);
            }
            CheckMicrophone(assembler, Interlocked.Read(ref lastPacket));
        }
        catch (OperationCanceledException) when (interruption != null && !cancellationToken.IsCancellationRequested)
        {
            throw new CalibrationFailedException(interruption);
        }
        finally
        {
            _registry.StateChanged -= OnStateChanged;
            _udp.Data -= OnData;
        }

        if (interruption != null)
            throw new CalibrationFailedException(interruption);

        Step("Switching the intercom's recording off");
        await _mqtt.SetRecordingAsync(DeviceId, false);
        _recordingOn = false;
        await _mqtt.RemoveEndpointAsync(DeviceId, _listen);
        _endpointAdded = false;

        try
        {
            return assembler.Assemble(MaxRecordingSamples);
        }
        catch (InvalidOperationException ex)
        {
            throw new CalibrationFailedException($"The microphone's packets do not make one recording. {Sentence(ex.Message)}");
        }
    }

    private static void CheckMicrophone(MicStreamAssembler assembler, long lastPacket)
    {
        if (assembler.Restarts > 0)
        {
            throw new CalibrationFailedException(
                "The intercom's microphone stream started over while it was recorded: its recording was "
                    + "switched on again, as a call or a conversation on it does."
            );
        }

        if (Stopwatch.GetElapsedTime(lastPacket) > MicrophoneStall)
        {
            throw new CalibrationFailedException(
                $"The intercom's microphone stopped for over {MicrophoneStall.TotalSeconds:0.0} s while it was "
                    + "recorded: its recording was switched off, or its endpoint removed."
            );
        }
    }

    // Undoes what the run changed; answers what it could not confirm, empty when it is all back.
    private async Task<List<string>> RestoreAsync()
    {
        var problems = new List<string>();

        if (_recordingOn || _endpointAdded)
        {
            Step("Switching the intercom's recording off");
            try
            {
                if (_recordingOn)
                {
                    await _mqtt.SetRecordingAsync(DeviceId, false);
                    _recordingOn = false;
                }
                if (_endpointAdded)
                {
                    await _mqtt.RemoveEndpointAsync(DeviceId, _listen);
                    _endpointAdded = false;
                }
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "Calibrate on {Device} could not switch the recording off", DeviceId);
                problems.Add($"its recording could not be switched off ({ex.Message})");
            }
        }

        if (_volumeSet)
        {
            Step($"Restoring the volume to {_originalVolume:0.0#}");
            await Attempt(problems, "the volume", async () =>
            {
                if (!await SetVolumeAsync(_originalVolume, _stopping))
                    problems.Add($"it did not report its volume back at {_originalVolume:0.0#} within {VolumeTimeout.TotalSeconds:0} s");
            });
        }

        if (_configPushed)
        {
            Step(
                Restarts(_measurement, _original)
                    ? "Restarting the intercom with its own audio configuration"
                    : "Restoring the intercom's own audio configuration"
            );
            await Attempt(problems, "the audio configuration", async () =>
            {
                var state = await ApplyAudioConfigAsync(_original, _stopping);
                if (state == null)
                {
                    problems.Add(
                        $"it did not report its own audio configuration, online, within {RestartTimeout.TotalSeconds:0} s"
                    );
                }
                else if (_volumeSet && !SameVolume(state.Volume, _originalVolume))
                {
                    // The volume is kept across the restart; should it not be, it is set again.
                    Logger.Warning(
                        "Calibrate on {Device}: the volume came back from the restart at {Volume}, not {Original}",
                        DeviceId,
                        state.Volume,
                        _originalVolume
                    );
                    if (!await SetVolumeAsync(_originalVolume, _stopping))
                        problems.Add($"its volume came back from the restart at {state.Volume}, not {_originalVolume:0.0#}");
                }
            });
        }

        return problems;
    }

    private async Task Attempt(List<string> problems, string what, Func<Task> restore)
    {
        try
        {
            await restore();
        }
        catch (OperationCanceledException)
        {
            problems.Add($"the app stopped before {what} was restored");
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Calibrate on {Device} could not restore {What}", DeviceId, what);
            problems.Add($"{what} could not be restored ({ex.Message})");
        }
    }

    // Pushes the audio_config and answers the first state after the push that reports it, online;
    // null when none does within the restart timeout.
    private async Task<DeviceState?> ApplyAudioConfigAsync(AudioConfiguration target, CancellationToken cancellationToken)
    {
        using var states = new StateWatch(_registry, DeviceId);
        var clock = Stopwatch.StartNew();

        await _mqtt.SetAudioConfigAsync(DeviceId, target);
        var pushed = clock.Elapsed;

        while (clock.Elapsed < RestartTimeout)
        {
            var (arrived, state) = await states.NextAsync(TimeSpan.FromSeconds(1), cancellationToken);
            if (arrived && state is { Online: true } && Matches(state.AudioConfig, target))
                return state;

            // Again at once on a fresh state that is online and another config, as after a restart
            // that the push missed; and every 10 s while the last state says online.
            var since = clock.Elapsed - pushed;
            if (
                (arrived && state is { Online: true } && since >= FreshRepushInterval)
                || (_registry.State(DeviceId)?.Online == true && since >= RepushInterval)
            )
            {
                Logger.Information("Calibrate on {Device}: pushing the audio configuration again", DeviceId);
                await _mqtt.SetAudioConfigAsync(DeviceId, target);
                pushed = clock.Elapsed;
            }
        }

        return null;
    }

    // Sets the volume and answers whether the state reports it, online, within the timeout. The
    // device publishes no state for a volume it already has, so its current state counts.
    private async Task<bool> SetVolumeAsync(double volume, CancellationToken cancellationToken)
    {
        using var states = new StateWatch(_registry, DeviceId);
        var clock = Stopwatch.StartNew();

        await _mqtt.SetVolumeAsync(DeviceId, volume);
        var pushed = clock.Elapsed;

        while (clock.Elapsed < VolumeTimeout)
        {
            var state = _registry.State(DeviceId);
            if (state is { Online: true } && SameVolume(state.Volume, volume))
                return true;

            if (state is { Online: true } && clock.Elapsed - pushed >= VolumeRepushInterval)
            {
                await _mqtt.SetVolumeAsync(DeviceId, volume);
                pushed = clock.Elapsed;
            }

            await states.NextAsync(TimeSpan.FromMilliseconds(500), cancellationToken);
        }

        return false;
    }

    private CalibrationStatus Final(bool cancelled, string? error, List<string> problems)
    {
        if (problems.Count == 0)
        {
            const string back = "the intercom is back in its own configuration";
            return cancelled
                ? Status(CalibrationStatus.Cancelled, null, true, $"Cancelled; {back}")
                : error != null
                    ? Status(CalibrationStatus.Failed, error, true, $"Failed; {back}")
                    : Status(CalibrationStatus.Done, null, true, $"Done; {back}");
        }

        var restore = $"the restore could not be confirmed: {string.Join("; ", problems)}. {MeasurementConfigNote}";
        var message = cancelled
            ? $"Cancelled, but {restore}"
            : error != null
                ? $"{Sentence(error)} And {restore}"
                : $"The measurement worked, but {restore}";

        return Status(CalibrationStatus.Failed, message, false, "Could not confirm the restore");
    }

    private void Step(string step)
    {
        _step = step;
        _service.Publish(DeviceId, Status(CalibrationStatus.Running, null, false));
    }

    private CalibrationStatus Status(string state, string? error, bool restored, string? step = null) =>
        new(state, step ?? _step, error, restored, _result);

    private object Record(CalibrationStatus status) =>
        new
        {
            DeviceId,
            Started = _started,
            Finished = DateTime.UtcNow,
            DeviceEndpoint = _deviceEndpoint.ToString(),
            MicrophoneEndpoint = _listen,
            OriginalAudioConfig = _original,
            OriginalVolume = _originalVolume,
            MeasurementAudioConfig = _measurement,
            MeasurementVolume,
            Plan,
            Sent = new { Datagrams = _datagramsSent, Stalls = _stalls },
            Microphone = _microphone is { } mic
                ? new
                {
                    mic.Datagrams,
                    mic.Packets,
                    mic.PacketBytes,
                    mic.PayloadSizes,
                    mic.OffPattern,
                    mic.FirstCounter,
                    mic.LastCounter,
                    mic.Missing,
                    mic.MissingSamples,
                    mic.Duplicates,
                    mic.Reordered,
                    mic.Restarts,
                    Samples = mic.Samples.Length,
                }
                : null,
            Status = status,
        };

    // The firmware keeps each number as a float, and reports that.
    private static bool Same(double a, double b) => (float)a == (float)b;

    // A notch field the device does not report is not compared.
    private static bool Same(double? actual, double? expected) =>
        actual is not { } a || expected is not { } e || Same(a, e);

    private static bool SameVolume(double? actual, double expected) =>
        actual is { } a && Math.Abs(a - expected) < 0.001;

    private static bool Matches(AudioConfiguration? actual, AudioConfiguration expected) =>
        actual != null
        && Same(actual.VolumeScaleLow, expected.VolumeScaleLow)
        && Same(actual.VolumeScaleHigh, expected.VolumeScaleHigh)
        && actual.EnableAudioProcessing == expected.EnableAudioProcessing
        && actual.AudioBufferMs == expected.AudioBufferMs
        && actual.MicrophoneGainBits == expected.MicrophoneGainBits
        && actual.RecordingAutoVolumeEnabled == expected.RecordingAutoVolumeEnabled
        && Same(actual.RecordingSmoothingFactor, expected.RecordingSmoothingFactor)
        && actual.PlaybackAutoVolumeEnabled == expected.PlaybackAutoVolumeEnabled
        && Same(actual.PlaybackTargetDb, expected.PlaybackTargetDb)
        && Same(actual.PlaybackNotchHz, expected.PlaybackNotchHz)
        && Same(actual.PlaybackNotchDb, expected.PlaybackNotchDb)
        && Same(actual.PlaybackNotchQ, expected.PlaybackNotchQ);

    // Whether the firmware restarts for this change: all but the microphone's gain, the recording's
    // auto volume and the notch are applied at a restart (Device::set_audio_configuration).
    private static bool Restarts(AudioConfiguration from, AudioConfiguration to) =>
        !Same(from.VolumeScaleLow, to.VolumeScaleLow)
        || !Same(from.VolumeScaleHigh, to.VolumeScaleHigh)
        || from.EnableAudioProcessing != to.EnableAudioProcessing
        || from.AudioBufferMs != to.AudioBufferMs
        || from.PlaybackAutoVolumeEnabled != to.PlaybackAutoVolumeEnabled
        || !Same(from.PlaybackTargetDb, to.PlaybackTargetDb);

    private static string Sentence(string text)
    {
        text = text.Trim();
        return text.Length == 0 || text.EndsWith('.') ? text : text + ".";
    }

    // Each state message the device publishes from its creation on, in order.
    private sealed class StateWatch : IDisposable
    {
        private readonly DeviceRegistry _registry;
        private readonly string _id;
        private readonly Channel<DeviceState?> _states = Channel.CreateUnbounded<DeviceState?>();

        public StateWatch(DeviceRegistry registry, string id)
        {
            _registry = registry;
            _id = id;
            _registry.StateChanged += OnStateChanged;
        }

        // The next state message, or none within the timeout.
        public async Task<(bool Arrived, DeviceState? State)> NextAsync(
            TimeSpan timeout,
            CancellationToken cancellationToken
        )
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout);
            try
            {
                return (true, await _states.Reader.ReadAsync(cts.Token));
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return (false, null);
            }
        }

        public void Dispose() => _registry.StateChanged -= OnStateChanged;

        private void OnStateChanged(string id, DeviceState? state)
        {
            if (string.Equals(id, _id, StringComparison.OrdinalIgnoreCase))
                _states.Writer.TryWrite(state);
        }
    }
}

// A run that failed, with the operator-readable reason.
internal sealed class CalibrationFailedException(string message) : Exception(message);
