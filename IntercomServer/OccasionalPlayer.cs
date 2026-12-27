using System.Diagnostics;
using System.Net;
using IntercomServer.ChatGpt;
using IntercomServer.Utils.Audio;
using Microsoft.Extensions.Hosting;
using Serilog;

namespace IntercomServer;

/// <summary>
/// Plays an Occasional track now and then, once, on a speaker drawn at random among the idle
/// ones: one sound at a time for the whole house. It waits a time drawn between the shortest and
/// the longest wait, then meets a moment, and draws the next wait once that moment is over. At a
/// moment inside the window, with an Occasional track in the active scheme, it plays the next
/// track of its round on an idle speaker, and skips the moment when no speaker is idle. A
/// <see cref="Trigger"/> cuts the wait short and meets a moment now, whatever the window, on a
/// speaker drawn or on the device it names, switched off or not; one that comes while a moment is
/// under way plays nothing. A round is the active scheme's Occasional tracks not yet played in it,
/// read from the store at each moment; once every one has played, a new round starts, whose first
/// is not the last one played unless it is the only one. A round is of one scheme: another set
/// active, the next moment starts a new round of it. The round is held in memory only. A speaker
/// is a device the server knows, online, advertising an endpoint and a format the server can send;
/// one whose occasional sounds are switched off (<see cref="ServerSettings.OccasionalSoundsOn"/>)
/// is never drawn, and a sound playing as it is switched off plays on. A speaker is idle with no
/// ambient playback, no sound <see cref="AudioSender.Interrupt"/> marked, no ChatGPT conversation,
/// and not calling, ringing or in a call. The sound is the track decoded into the speaker's format,
/// brought to the loudness <see cref="ServerSettings"/> holds as its start, its peaks limited
/// (<see cref="Levelling.ApplyLimited"/>), and sent once in real time, each chunk to the endpoint
/// the device advertises now; it ends early once the device is offline or removed, advertises no
/// endpoint or another format, or the server stops, whose shutdown waits for it. It gives way: it
/// ends, not to resume, with nothing more sent, once its speaker is idle no more, and at once at
/// an ambient start on its speaker, refused or not. Its track has had its turn in the round all
/// the same.
/// </summary>
internal sealed class OccasionalPlayer(
    OccasionalConfiguration configuration,
    TrackStore tracks,
    AudioDecoder decoder,
    AudioSender sender,
    DeviceManager devices,
    AmbientPlayer ambient,
    ConversationManager conversations,
    ServerSettings settings
) : IHostedService
{
    private static readonly ILogger Logger = Log.ForContext<OccasionalPlayer>();

    private readonly CancellationTokenSource _stopping = new();
    private Task _moments = Task.CompletedTask;

    // Under the lock: the device the latest moment drew, and whether an ambient start has come to
    // it since. A chunk is checked and sent under it too, so none goes out once a start has come.
    private readonly Lock _syncRoot = new();
    private Device? _speaker;
    private bool _gaveWay;

    // Under the lock: what a trigger completes while the player waits for its next moment, and
    // null while a moment is under way.
    private TaskCompletionSource<Request>? _trigger;

    // Read and written only by the moments, one after another: the names played in this round,
    // ignoring case, as a name is unique in its scheme; and the last one played.
    private readonly HashSet<string> _played = new(StringComparer.OrdinalIgnoreCase);
    private string? _lastPlayed;

    // Under the store's lock: whether another scheme has been set active since the last pick.
    private bool _schemeChanged;

    Task IHostedService.StartAsync(CancellationToken cancellationToken)
    {
        tracks.ActiveSchemeChanged += (_, _) => _schemeChanged = true;
        ambient.Starting += (_, e) =>
        {
            lock (_syncRoot)
            {
                if (_speaker?.DeviceId == e.Device.DeviceId)
                    _gaveWay = true;
            }
        };
        _moments = RunAsync(_stopping.Token);
        return Task.CompletedTask;
    }

    /// <summary>Ends a sound that plays, and returns once it has ended.</summary>
    async Task IHostedService.StopAsync(CancellationToken cancellationToken)
    {
        await _stopping.CancelAsync();
        await _moments.WaitAsync(cancellationToken);
    }

    /// <summary>
    /// Meets a moment now, cutting the wait short, whatever the window: on the device
    /// <paramref name="deviceId"/> names, switched off or not, or, with none, on a speaker drawn
    /// among the idle ones. While a moment is under way, a sound playing included, it plays nothing and
    /// is not kept for later. It returns at once: the moment runs on the player's own task, off
    /// the MQTT handler.
    /// </summary>
    public void Trigger(string? deviceId)
    {
        if (deviceId == null)
            Logger.Information("Received a trigger of the occasional sound");
        else
            Logger.Information("Received a trigger of the occasional sound on device {Device}", deviceId);

        lock (_syncRoot)
        {
            if (_trigger is { } trigger)
            {
                // Its continuations run asynchronously, so the moment does not start on this thread.
                trigger.SetResult(new Request(deviceId));
                _trigger = null;
                return;
            }
        }

        Logger.Information("A moment of the occasional sound is under way, so the trigger plays nothing");
    }

    private async Task RunAsync(CancellationToken stopping)
    {
        try
        {
            while (true)
            {
                var trigger = await WaitAsync(stopping);
                try
                {
                    await MomentAsync(trigger, stopping);
                }
                catch (Exception ex) when (!stopping.IsCancellationRequested)
                {
                    Logger.Error(ex, "A moment of the occasional sound failed");
                }
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
    }

    // Waits a wait drawn at random, or until a trigger cuts it short, and returns that trigger, or
    // null once the wait has run its course. From its return until the next wait, a moment is
    // under way, and a trigger finds nothing to take it.
    private async Task<Request?> WaitAsync(CancellationToken stopping)
    {
        var trigger = new TaskCompletionSource<Request>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_syncRoot)
            _trigger = trigger;

        using (var wait = CancellationTokenSource.CreateLinkedTokenSource(stopping))
        {
            await Task.WhenAny(Task.Delay(NextWait(), wait.Token), trigger.Task);
            // Ends the delay a trigger cut short.
            await wait.CancelAsync();
        }

        lock (_syncRoot)
            _trigger = null;
        stopping.ThrowIfCancellationRequested();

        // One that came as the wait ran its course takes the moment all the same.
        return trigger.Task.IsCompleted ? await trigger.Task : null;
    }

    // A wait drawn at random from the shortest to the longest.
    private TimeSpan NextWait() =>
        configuration.ShortestWait + (configuration.LongestWait - configuration.ShortestWait) * Random.Shared.NextDouble();

    // A moment the wait met, with trigger null, or one a trigger met.
    private async Task MomentAsync(Request? trigger, CancellationToken stopping)
    {
        if (trigger == null && !configuration.WindowHolds(TimeOnly.FromDateTime(DateTime.Now)))
            return;

        if (await tracks.OpenActiveAsync(Pick, stopping) is not var (track, audio))
        {
            if (trigger != null)
                Logger.Information("No track is set to Occasional, so the trigger plays no occasional sound");
            return;
        }

        var named = trigger?.DeviceId;
        Speaker? speaker;
        var why = "";
        MeasuredAudio measured;
        await using (audio)
        {
            lock (_syncRoot)
            {
                speaker = named == null ? Drawn() : Named(named, out why);
                _speaker = speaker?.Device;
                _gaveWay = false;
            }

            if (speaker == null)
            {
                if (named == null)
                    Logger.Information("No speaker is idle, so this moment plays no occasional sound");
                else
                    Logger.Warning("Device {Device} {Why}, so the trigger plays no occasional sound on it", named, why);
                return;
            }

            _played.Add(track.Name);
            _lastPlayed = track.Name;

            try
            {
                measured = await decoder.DecodeMeasuredAsync(track.Name, audio, speaker.Format, stopping);
            }
            catch (InvalidOperationException ex)
            {
                Logger.Warning(
                    "The occasional track {Track} does not play on device {Device}: {Detail}",
                    track.Name,
                    speaker.Device.DeviceId,
                    ex.Message
                );
                return;
            }
        }

        if (measured.Pcm.Length == 0)
        {
            Logger.Warning(
                "The occasional track {Track} does not play on device {Device}: it decodes to no audio",
                track.Name,
                speaker.Device.DeviceId
            );
            return;
        }

        var loudness = settings.OccasionalLoudness;
        var (gain, reduction) = Levelling.ApplyLimited(measured, loudness, speaker.Format.SampleRate);
        Logger.Information(
            "Playing occasional track {Track} on device {Device} at a gain of {Gain:0.0} dB to {Target:0.0} LUFS: "
                + "it measures {Loudness:0.0} LUFS with a peak of {Peak:0.0} dBFS, and the limiter takes up to {Reduction:0.0} dB off it",
            track.Name,
            speaker.Device.DeviceId,
            gain,
            loudness,
            measured.Loudness,
            measured.Peak,
            reduction
        );
        await StreamAsync(speaker, measured.Pcm, stopping);
        Logger.Information("Ended occasional track {Track} on device {Device}", track.Name, speaker.Device.DeviceId);
    }

    // Under the store's lock: an Occasional track of the active scheme at random among those the
    // round has not played, after a new round's start once it has played them all, or once another
    // scheme is active; a new round's first is not the last one played unless it is the only
    // Occasional track.
    private Track? Pick(IReadOnlyList<Track> all)
    {
        if (_schemeChanged)
        {
            _schemeChanged = false;
            _played.Clear();
            _lastPlayed = null;
        }

        var occasional = all.Where(track => track.State == TrackState.Occasional).ToList();
        var due = occasional.Where(track => !_played.Contains(track.Name)).ToList();
        if (due.Count == 0)
        {
            _played.Clear();
            due = occasional;
        }

        var candidates =
            _played.Count == 0 && due.Count > 1
                ? due.Where(track => !string.Equals(track.Name, _lastPlayed, StringComparison.OrdinalIgnoreCase)).ToList()
                : due;

        return candidates.Count == 0 ? null : candidates[Random.Shared.Next(candidates.Count)];
    }

    // A speaker drawn at random among the idle ones, or null when none is idle.
    private Speaker? Drawn()
    {
        var idle = Speakers().Where(candidate => Idle(candidate.Device)).ToList();
        return idle.Count == 0 ? null : idle[Random.Shared.Next(idle.Count)];
    }

    // The device a trigger names, switched off or not, when the server knows it, it is a speaker
    // and it is idle; else null, and why.
    private Speaker? Named(string deviceId, out string why)
    {
        if (!devices.TryGet(deviceId, out var device))
        {
            why = "is not known to the server";
            return null;
        }

        var speaker = AsSpeaker(device, out why);
        if (speaker != null && !Idle(device))
        {
            why = "is busy";
            return null;
        }

        return speaker;
    }

    // Every device the server knows that is a speaker and whose occasional sounds are on.
    private IEnumerable<Speaker> Speakers()
    {
        foreach (var device in devices.GetAll())
        {
            if (settings.OccasionalSoundsOn(device.DeviceId) && AsSpeaker(device, out _) is { } speaker)
                yield return speaker;
        }
    }

    // The device as a speaker, its switch aside, when it is online and advertises an endpoint and a
    // format the server can send; else null, and why. An intercom's enabled bounds calls and the
    // doorbell, not this.
    private static Speaker? AsSpeaker(Device device, out string why)
    {
        why = "";
        if (device.State?.Online != true)
            why = "is offline";
        else if (Endpoint(device) == null)
            why = "advertises no audio endpoint the server can parse";
        else if (device.OutputFormat is not { } format)
            why = "advertises no audio_formats.out the server can send";
        else
            return new Speaker(device, format);
        return null;
    }

    // A ChatGPT conversation marks its sound only once its session with OpenAI is up, so the
    // conversation is asked too. A call marks each device in it from its ring to its end.
    private bool Idle(Device device) =>
        !ambient.HasPlayback(device)
        && sender.Uninterrupted(device.DeviceId).IsCompleted
        && !conversations.IsChatting(device);

    /// <summary>
    /// Sends <paramref name="pcm"/> once, in chunks of <see cref="Constants.AudioChunkSize"/>,
    /// paced in real time from the first, each to the endpoint the device advertises now. It ends
    /// early, with the rest unsent, once the device is offline or removed, advertises no endpoint
    /// or another format, is idle no more or has had an ambient start, or the server stops. Each
    /// chunk is refused once another sound <see cref="AudioSender.Interrupt"/> marks plays to the
    /// device, so none of it goes out after that sound's start.
    /// </summary>
    private async Task StreamAsync(Speaker speaker, byte[] pcm, CancellationToken stopping)
    {
        var (device, format) = speaker;
        // A whole number of frames, as AudioStreaming's chunks.
        var chunkBytes = format.SampleRate * (int)Constants.AudioChunkSize.TotalMilliseconds / 1000 * 2;
        var stopwatch = Stopwatch.StartNew();

        for (var offset = 0; offset < pcm.Length; offset += chunkBytes)
        {
            var delay = TimeSpan.FromSeconds((double)offset / format.BytesPerSecond) - stopwatch.Elapsed;
            if (delay.Ticks > 0)
                await Task.Delay(delay, stopping).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

            if (stopping.IsCancellationRequested)
            {
                Logger.Information("The server stops, so the occasional sound on device {Device} ends", device.DeviceId);
                return;
            }

            if (
                device.State?.Online != true
                || !devices.TryGet(device.DeviceId, out var known)
                || known != device
            )
            {
                Logger.Warning(
                    "Device {Device} is offline or removed, so its occasional sound ends",
                    device.DeviceId
                );
                return;
            }

            if (Endpoint(device) is not { } endpoint || device.OutputFormat != format)
            {
                Logger.Warning(
                    "Device {Device} no longer advertises an audio endpoint and the format {Format} its occasional sound is in, so the sound ends",
                    device.DeviceId,
                    format
                );
                return;
            }

            bool sent;
            lock (_syncRoot)
                sent =
                    !_gaveWay
                    && Idle(device)
                    && sender.SendUnlessInterrupted(
                        device.DeviceId,
                        endpoint,
                        format,
                        pcm.AsSpan(offset, Math.Min(chunkBytes, pcm.Length - offset))
                    );

            if (!sent)
            {
                Logger.Information("Device {Device} is busy, so its occasional sound gives way", device.DeviceId);
                return;
            }
        }
    }

    private static IPEndPoint? Endpoint(Device device) =>
        device.Configuration?.Endpoint is { } advertised && IPEndPoint.TryParse(advertised, out var endpoint)
            ? endpoint
            : null;

    /// <summary>A device a sound can play on, and the format it is sent in.</summary>
    private sealed record Speaker(Device Device, AudioFormat Format);

    /// <summary>A trigger: the device it names, or null for a speaker drawn.</summary>
    private sealed record Request(string? DeviceId);
}
