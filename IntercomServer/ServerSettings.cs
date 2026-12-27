using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Hosting;
using Serilog;

namespace IntercomServer;

/// <summary>
/// The settings the server keeps at run time, set over MQTT rather than in its environment, and
/// kept in <c>&lt;DATA_DIR&gt;/settings.json</c> across restarts: the occasional sound's
/// loudness, and, per device, whether the occasional player may draw it. A setting never set has
/// its default, and the file holds only what has been set. The server publishes the loudness,
/// retained, on <see cref="StateTopic"/> (<see cref="State"/>), and each device's setting as its
/// "Occasional sounds" switch (<see cref="DeviceSwitches"/>).
/// </summary>
internal sealed class ServerSettings(DataConfiguration data) : IHostedService
{
    /// <summary>Where the server publishes the settings that are no device's, retained, as a JSON object.</summary>
    public const string StateTopic = "intercom/server/state";

    /// <summary>The occasional sound's loudness, in LUFS, until it is set.</summary>
    public const double DefaultOccasionalLoudness = -20;

    /// <summary>The quietest the occasional sound's loudness may be set to, in LUFS.</summary>
    public const double QuietestOccasionalLoudness = -60;

    /// <summary>The loudest the occasional sound's loudness may be set to, in LUFS.</summary>
    public const double LoudestOccasionalLoudness = -10;

    // The name of the occasional sound's loudness in the file and in the state.
    private const string OccasionalLoudnessName = "occasional_loudness";

    // The name in the file of the object that holds, by device id, whether the device's occasional
    // sounds are on.
    private const string OccasionalSoundsName = "occasional_sounds";

    private static readonly ILogger Logger = Log.ForContext<ServerSettings>();

    private readonly string _path = Path.GetFullPath(Path.Combine(data.Directory, "settings.json"));
    private readonly SemaphoreSlim _lock = new(1, 1);
    private volatile Kept _kept = new(null, ImmutableDictionary<string, bool>.Empty);

    /// <summary>
    /// The integrated loudness, in LUFS, every occasional sound is levelled to, from the next one
    /// that starts after it is set.
    /// </summary>
    public double OccasionalLoudness => _kept.OccasionalLoudness ?? DefaultOccasionalLoudness;

    /// <summary>
    /// Whether the occasional player may draw the device <paramref name="deviceId"/>: on until it
    /// is set off.
    /// </summary>
    public bool OccasionalSoundsOn(string deviceId) => _kept.OccasionalSounds.GetValueOrDefault(deviceId, true);

    /// <summary>Whether <paramref name="loudness"/> is one the occasional sound's may be set to.</summary>
    public static bool IsOccasionalLoudness(double loudness) =>
        loudness >= QuietestOccasionalLoudness && loudness <= LoudestOccasionalLoudness;

    /// <summary>
    /// Reads the settings the file keeps. The file is the data volume's, which the operator can
    /// write by hand: one that holds no JSON object, or a setting not of its form, is ignored with
    /// a warning, and what is ignored keeps its default until it is set.
    /// </summary>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_path))
            return;

        var text = await File.ReadAllTextAsync(_path, cancellationToken);
        JsonNode? file;
        try
        {
            file = JsonNode.Parse(text);
        }
        catch (JsonException ex)
        {
            Logger.Warning("Ignoring the settings file {Path}, which holds no JSON: {Detail}", _path, ex.Message);
            return;
        }

        if (file is not JsonObject settings)
        {
            Logger.Warning("Ignoring the settings file {Path}, which holds no JSON object", _path);
            return;
        }

        _kept = new Kept(ReadOccasionalLoudness(settings), ReadOccasionalSounds(settings));
        if (_kept.OccasionalLoudness is { } loudness)
            Logger.Information("The occasional sound's loudness is {Loudness} LUFS, as {Path} keeps it", loudness, _path);
        var off = _kept.OccasionalSounds.Where(device => !device.Value).Select(device => device.Key).Order().ToList();
        if (off.Count > 0)
            Logger.Information("The occasional sounds are off on devices {Devices}, as {Path} keeps it", off, _path);
    }

    // The loudness the file holds, or null when it holds none, or none to use.
    private double? ReadOccasionalLoudness(JsonObject settings)
    {
        if (settings[OccasionalLoudnessName] is not { } loudness)
            return null;

        if (
            loudness.GetValueKind() == JsonValueKind.Number
            && loudness.GetValue<double>() is var value
            && IsOccasionalLoudness(value)
        )
            return value;

        Logger.Warning(
            "Ignoring the occasional loudness {Loudness} in the settings file {Path}, which is not a loudness from {Quietest} to {Loudest} LUFS",
            loudness.ToJsonString(),
            _path,
            QuietestOccasionalLoudness,
            LoudestOccasionalLoudness
        );
        return null;
    }

    // The devices the file says are on or off, each by its id; one it says anything else of is left out.
    private ImmutableDictionary<string, bool> ReadOccasionalSounds(JsonObject settings)
    {
        var devices = ImmutableDictionary<string, bool>.Empty;
        if (settings[OccasionalSoundsName] is not { } occasionalSounds)
            return devices;

        if (occasionalSounds is not JsonObject byDevice)
        {
            Logger.Warning(
                "Ignoring the occasional sounds {OccasionalSounds} in the settings file {Path}, which are not a JSON object by device id",
                occasionalSounds.ToJsonString(),
                _path
            );
            return devices;
        }

        foreach (var (deviceId, on) in byDevice)
        {
            if (on?.GetValueKind() is JsonValueKind.True or JsonValueKind.False)
                devices = devices.SetItem(deviceId, on.GetValue<bool>());
            else
                Logger.Warning(
                    "Ignoring the occasional sounds {OccasionalSounds} of device {Device} in the settings file {Path}, which are not true or false",
                    on?.ToJsonString() ?? "null",
                    deviceId,
                    _path
                );
        }
        return devices;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// Sets the occasional sound's loudness, one <see cref="IsOccasionalLoudness"/> allows, and
    /// keeps it in the file.
    /// </summary>
    public Task SetOccasionalLoudnessAsync(double loudness, CancellationToken cancellationToken)
    {
        if (!IsOccasionalLoudness(loudness))
            throw new ArgumentOutOfRangeException(nameof(loudness), loudness, null);

        return SetAsync(kept => kept with { OccasionalLoudness = loudness }, cancellationToken);
    }

    /// <summary>
    /// Sets whether the occasional player may draw the device <paramref name="deviceId"/>, from the
    /// next speaker it draws, and keeps it in the file.
    /// </summary>
    public Task SetOccasionalSoundsAsync(string deviceId, bool on, CancellationToken cancellationToken) =>
        SetAsync(kept => kept with { OccasionalSounds = kept.OccasionalSounds.SetItem(deviceId, on) }, cancellationToken);

    /// <summary>The settings as the server publishes them on <see cref="StateTopic"/>.</summary>
    public string State() => new JsonObject { [OccasionalLoudnessName] = OccasionalLoudness }.ToJsonString();

    // Changes what is kept, in the file and then here. The file is written whole, to a temporary
    // file renamed over it, so a write the process does not finish leaves the one before.
    private async Task SetAsync(Func<Kept, Kept> change, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            var kept = change(_kept);
            var directory = Path.GetDirectoryName(_path)!;
            Directory.CreateDirectory(directory);
            var temporary = Path.Combine(directory, $".settings.{Guid.NewGuid():N}.tmp");
            try
            {
                await File.WriteAllTextAsync(temporary, FileOf(kept).ToJsonString(), cancellationToken);
                File.Move(temporary, _path, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }

            _kept = kept;
        }
        finally
        {
            _lock.Release();
        }
    }

    private static JsonObject FileOf(Kept kept)
    {
        var file = new JsonObject();
        if (kept.OccasionalLoudness is { } loudness)
            file[OccasionalLoudnessName] = loudness;
        if (!kept.OccasionalSounds.IsEmpty)
            file[OccasionalSoundsName] = new JsonObject(
                kept.OccasionalSounds.Select(device => KeyValuePair.Create(device.Key, (JsonNode?)device.Value))
            );
        return file;
    }

    /// <summary>
    /// What has been set: the loudness, or null while it never was, and, by device id, whether the
    /// device's occasional sounds are on.
    /// </summary>
    private sealed record Kept(double? OccasionalLoudness, ImmutableDictionary<string, bool> OccasionalSounds);
}
