using System.Text.Json.Serialization;
using IntercomServer.Utils;
using IntercomServer.Utils.Audio.Calibration;
using IntercomTestWeb.Services;

namespace IntercomTestWeb.Models;

// REST request/response bodies (§6.1). Serialized with IntercomJson (snake_case); single-word
// fields like "volume"/"enabled"/"action" are unaffected by the naming policy.

public sealed record VolumeRequest(double Volume);

public sealed record EnabledRequest(bool Enabled);

public sealed record ActionRequest(string Action);

public sealed record AutoAcceptRequest(bool Enabled);

// The occasional sound's loudness, in LUFS, which IntercomServer takes from -40 to -10.
public sealed record OccasionalLoudnessRequest(double Loudness);

// GET /api/devices snapshot. The browser primarily builds its state from the /ws/events replay; this
// endpoint is the equivalent read model for debugging and parity with the spec.
public sealed record RealDeviceEntry(string Id, DeviceConfiguration? Config, DeviceState? State);

// PodEndpoint is null where the device has no choice of endpoint (no SIM_ADVERTISE_HOST).
public sealed record SimDeviceEntry(
    string Id,
    DeviceConfiguration Config,
    DeviceState State,
    DeviceLedAction? LedRed,
    DeviceLedAction? LedGreen,
    bool? PodEndpoint
);

public sealed record DevicesSnapshot(
    IReadOnlyList<RealDeviceEntry> RealDevices,
    IReadOnlyList<SimDeviceEntry> SimDevices,
    bool AutoAccept
);

// A Calibrate run's status: GET/POST /api/devices/{id}/calibration, and the "calibration" event.
// State is "running", "done", "failed" or "cancelled"; "done" only once the restore is confirmed.
// Restored says the device's own audio_config and volume are confirmed back (or were never
// changed). Result is set once the analysis is done, while the run may still be restoring. Error
// and result are written as null, not left out, and the result's fields all are, a number that is
// not finite as null (CalibrationJson).
public sealed record CalibrationStatus(
    string State,
    string Step,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Error,
    bool Restored,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    [property: JsonConverter(typeof(ResonanceResultJsonConverter))]
        ResonanceResult? Result
)
{
    public const string Running = "running";
    public const string Done = "done";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";
}
