using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using IntercomServer.Utils;
using IntercomTestWeb.Models;
using Microsoft.Extensions.Hosting;
using Serilog;

namespace IntercomTestWeb.Services;

// Calibrate: finds an intercom's case resonance, for its playback notch. It switches the intercom to
// its raw microphone, plays log sweeps through its speaker, records the microphone and analyses
// that (CalibrationRun has the procedure). The run is the backend's, not the browser's: it goes on
// when the page closes, and DELETE cancels it. Either way it puts the intercom's own audio_config
// and volume back.
//
// One run at a time in the whole app: it holds the intercom's speaker and a UDP port of the
// simulated devices' pool. The latest status per device is kept for GET and for the /ws/events
// replay; a device that leaves the bus takes its status with it.
public sealed class CalibrationService(
    DeviceRegistry registry,
    MqttControlService mqtt,
    SimUdpEndpoints udpEndpoints,
    EventHub hub,
    DataPaths paths
) : IHostedService
{
    private static readonly ILogger Logger = Log.ForContext<CalibrationService>();

    private readonly Lock _syncRoot = new();
    private readonly ConcurrentDictionary<string, CalibrationStatus> _latest =
        new(StringComparer.OrdinalIgnoreCase);
    // Cancelled when the host stops waiting for StopAsync: a restore still going is abandoned then.
    private readonly CancellationTokenSource _stopping = new();
    private CalibrationRun? _current;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        registry.StateChanged += OnStateChanged;
        return Task.CompletedTask;
    }

    // Cancels a run that is going, and waits for its restore while the host lets it.
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        registry.StateChanged -= OnStateChanged;

        CalibrationRun? run;
        lock (_syncRoot)
            run = _current;

        if (run == null)
            return;

        Logger.Information(
            "The app stops while Calibrate runs on {Device}: cancelling it, and restoring the intercom",
            run.DeviceId
        );

        run.Cancel();

        await using (cancellationToken.Register(() => _stopping.Cancel()))
            await run.Completion;
    }

    // Starts a run, or throws CalibrationRefusedException with the status code and the reason.
    public CalibrationStatus Start(string id)
    {
        lock (_syncRoot)
        {
            if (_current != null)
            {
                throw new CalibrationRefusedException(
                    StatusCodes.Status409Conflict,
                    $"Calibrate is already running on {_current.DeviceId}. One run goes at a time, "
                        + "since it holds the intercom's speaker and a UDP port."
                );
            }

            if (!registry.TryGet(id, out var device))
                throw Refused(StatusCodes.Status404NotFound, $"No intercom {id} is known.");

            var state = device.State;
            if (state?.Online != true)
                throw Refused($"{device.Id} is offline.");
            if (state.AudioConfig is not { } audioConfig)
                throw Refused($"{device.Id} reports no audio configuration in its state.");
            if (state.Volume is not { } volume)
                throw Refused($"{device.Id} reports no volume in its state.");
            if (state.Recording == true)
            {
                throw Refused(
                    $"{device.Id} is recording, so a call or a conversation is on. Calibrate it when that has ended."
                );
            }
            if (!TryParseIPv4(device.Config?.Endpoint, out var deviceEndpoint))
            {
                throw Refused(
                    $"{device.Id} advertises no IPv4 endpoint in its configuration ('{device.Config?.Endpoint}')."
                );
            }

            UdpAudioServer udp;
            int port;
            try
            {
                (udp, port) = udpEndpoints.Open();
            }
            catch (Exception ex)
            {
                throw Refused($"Calibrate needs a UDP port for the intercom's microphone. {ex.Message}.");
            }

            var listen = udpEndpoints.Advertised(port, podEndpoint: false);
            if (
                listen.AddressFamily != AddressFamily.InterNetwork
                || IPAddress.IsLoopback(listen.Address)
                || CalibrationRun.LiteralEndpoint(listen) == null
            )
            {
                udpEndpoints.Release(udp, port);
                throw Refused(
                    $"This host has no IPv4 address an intercom can send its microphone to ({listen.Address})."
                );
            }

            var run = new CalibrationRun(
                this,
                registry,
                mqtt,
                udpEndpoints,
                paths,
                device.Id,
                deviceEndpoint,
                udp,
                port,
                listen,
                audioConfig,
                volume,
                _stopping.Token
            );
            _current = run;

            Logger.Information(
                "Calibrate starts on {Device} at {Endpoint}, its microphone to {Listen}",
                device.Id,
                deviceEndpoint,
                listen
            );

            return run.Start();
        }
    }

    // Cancels the device's run, if it has one going; the run then restores the intercom.
    public void Cancel(string id)
    {
        lock (_syncRoot)
        {
            if (_current != null && string.Equals(_current.DeviceId, id, StringComparison.OrdinalIgnoreCase))
            {
                Logger.Information("Calibrate on {Device} is cancelled", _current.DeviceId);
                _current.Cancel();
            }
        }
    }

    public CalibrationStatus? Latest(string id) => _latest.GetValueOrDefault(id);

    public IReadOnlyList<CalibrationMessage> Snapshot() =>
        _latest.Select(kvp => new CalibrationMessage(kvp.Key, kvp.Value)).ToList();

    internal void Publish(string id, CalibrationStatus status)
    {
        _latest[id] = status;
        hub.Broadcast(new CalibrationMessage(id, status));
    }

    // The run's last status: the gate opens first, so a browser that starts another run on it is
    // not refused.
    internal void Finish(CalibrationRun run, CalibrationStatus status)
    {
        lock (_syncRoot)
        {
            if (_current == run)
                _current = null;
        }

        Publish(run.DeviceId, status);
    }

    private void OnStateChanged(string id, DeviceState? state)
    {
        if (state != null)
            return;

        lock (_syncRoot)
        {
            if (_current == null || !string.Equals(_current.DeviceId, id, StringComparison.OrdinalIgnoreCase))
                _latest.TryRemove(id, out _);
        }
    }

    private static bool TryParseIPv4(string? endpoint, out IPEndPoint result)
    {
        if (
            IPEndPoint.TryParse(endpoint ?? "", out var parsed)
            && parsed.AddressFamily == AddressFamily.InterNetwork
            && parsed.Port > 0
        )
        {
            result = parsed;
            return true;
        }

        result = null!;
        return false;
    }

    private static CalibrationRefusedException Refused(string message) =>
        new(StatusCodes.Status422UnprocessableEntity, message);

    private static CalibrationRefusedException Refused(int statusCode, string message) =>
        new(statusCode, message);
}

// A run that does not start: the status code and why, for the REST answer.
public sealed class CalibrationRefusedException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}
