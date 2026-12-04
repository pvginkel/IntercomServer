using IntercomServer.Utils;
using IntercomTestWeb.Models;
using IntercomTestWeb.Services;
using Serilog;

namespace IntercomTestWeb.Endpoints;

// REST command surface (§6.1). Every handler is a thin pass-through to an MQTT publish or a service
// call; there is no shadow state.
public static class ApiEndpoints
{
    private static readonly ILogger Logger = Log.ForContext(typeof(ApiEndpoints));

    public static void MapApiEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        api.MapGet(
            "/devices",
            (DeviceRegistry registry, SimDeviceManager sim, SettingsStore settings) =>
                new DevicesSnapshot(registry.Snapshot(), sim.Snapshot(), settings.AutoAccept)
        );

        // ---- Real devices ----
        api.MapPost(
            "/devices/{id}/volume",
            (string id, VolumeRequest req, MqttControlService mqtt) =>
                Run(() => mqtt.SetVolumeAsync(id, req.Volume))
        );

        api.MapPost(
            "/devices/{id}/enabled",
            (string id, EnabledRequest req, MqttControlService mqtt) =>
                Run(() => mqtt.SetEnabledAsync(id, req.Enabled))
        );

        api.MapPost(
            "/devices/{id}/occasional-sound",
            (string id, MqttControlService mqtt) => Run(() => mqtt.PlayOccasionalSoundAsync(id))
        );

        api.MapPost(
            "/devices/{id}/identify",
            (string id, MqttControlService mqtt) => Run(() => mqtt.IdentifyAsync(id))
        );

        api.MapPost(
            "/devices/{id}/restart",
            (string id, MqttControlService mqtt) => Run(() => mqtt.RestartAsync(id))
        );

        api.MapPost(
            "/devices/{id}/audio-config",
            (string id, AudioConfiguration config, MqttControlService mqtt) =>
                Run(() => mqtt.SetAudioConfigAsync(id, config))
        );

        api.MapDelete(
            "/devices/{id}",
            (string id, MqttControlService mqtt) => Run(() => mqtt.RemoveRealDeviceAsync(id))
        );

        // Calibrate (CalibrationService). POST starts a run: 202 with its status, 409 while a run
        // goes on any device, 404 or 422 with the reason when a check fails. DELETE cancels the
        // device's run, which then restores the intercom; GET is the device's latest status. Saving
        // the notch it finds is the client's: it pushes the audio config through /audio-config.
        api.MapPost(
            "/devices/{id}/calibration",
            (string id, CalibrationService calibration) =>
            {
                try
                {
                    return Results.Accepted($"/api/devices/{id}/calibration", calibration.Start(id));
                }
                catch (CalibrationRefusedException ex)
                {
                    return Results.Problem(ex.Message, statusCode: ex.StatusCode);
                }
            }
        );

        api.MapDelete(
            "/devices/{id}/calibration",
            (string id, CalibrationService calibration) =>
            {
                calibration.Cancel(id);
                return Results.NoContent();
            }
        );

        api.MapGet(
            "/devices/{id}/calibration",
            (string id, CalibrationService calibration) =>
                calibration.Latest(id) is { } status ? Results.Ok(status) : Results.NotFound()
        );

        // ---- Simulated devices ----
        api.MapPost(
            "/sim-devices",
            async (SimDeviceManager sim) =>
            {
                try
                {
                    return Results.Ok(await sim.AddAsync());
                }
                catch (Exception ex)
                {
                    Logger.Error(ex, "Failed to add a simulated device");
                    return Problem(ex);
                }
            }
        );

        api.MapDelete(
            "/sim-devices/{id}",
            (string id, SimDeviceManager sim) => Run(() => sim.RemoveAsync(id))
        );

        api.MapPost(
            "/sim-devices/{id}/action",
            (string id, ActionRequest req, SimDeviceManager sim) =>
                Run(() => sim.SendActionAsync(id, req.Action))
        );

        api.MapPost(
            "/sim-devices/{id}/pod-endpoint",
            (string id, EnabledRequest req, SimDeviceManager sim) =>
                Run(() => sim.SetPodEndpointAsync(id, req.Enabled))
        );

        // ---- Server-level ----
        api.MapPost(
            "/server/doorbell",
            (MqttControlService mqtt) => Run(() => mqtt.RingDoorbellAsync())
        );

        api.MapPost(
            "/server/occasional-sound",
            (MqttControlService mqtt) => Run(() => mqtt.PlayOccasionalSoundAsync())
        );

        api.MapPost(
            "/server/occasional-loudness",
            (OccasionalLoudnessRequest req, MqttControlService mqtt) =>
                Run(() => mqtt.SetOccasionalLoudnessAsync(req.Loudness))
        );

        api.MapPost(
            "/server/auto-accept",
            (AutoAcceptRequest req, MqttControlService mqtt) =>
                Run(() => mqtt.SetAutoAcceptAsync(req.Enabled))
        );
    }

    // Runs a command and maps any failure (e.g. the broker being down) to a 502 rather than a 500.
    private static async Task<IResult> Run(Func<Task> action)
    {
        try
        {
            await action();
            return Results.NoContent();
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Command failed");
            return Problem(ex);
        }
    }

    private static IResult Problem(Exception ex) =>
        Results.Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway);
}
