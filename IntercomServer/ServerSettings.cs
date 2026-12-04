using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Hosting;
using Serilog;

namespace IntercomServer;

/// <summary>
/// The settings the server keeps at run time, set over MQTT rather than in its environment, and
/// kept in <c>&lt;DATA_DIR&gt;/settings.json</c> across restarts: the occasional sound's
/// loudness. A setting never set has its default. The server publishes them, retained, on
/// <see cref="StateTopic"/> (<see cref="State"/>).
/// </summary>
internal sealed class ServerSettings(DataConfiguration data) : IHostedService
{
    /// <summary>Where the server publishes its settings, retained, as a JSON object.</summary>
    public const string StateTopic = "intercom/server/state";

    /// <summary>The occasional sound's loudness, in LUFS, until it is set.</summary>
    public const double DefaultOccasionalLoudness = -20;

    /// <summary>The quietest the occasional sound's loudness may be set to, in LUFS.</summary>
    public const double QuietestOccasionalLoudness = -40;

    /// <summary>The loudest the occasional sound's loudness may be set to, in LUFS.</summary>
    public const double LoudestOccasionalLoudness = -10;

    // The name of the occasional sound's loudness in the file and in the state.
    private const string OccasionalLoudnessName = "occasional_loudness";

    private static readonly ILogger Logger = Log.ForContext<ServerSettings>();

    private readonly string _path = Path.GetFullPath(Path.Combine(data.Directory, "settings.json"));
    private readonly SemaphoreSlim _lock = new(1, 1);
    private double _occasionalLoudness = DefaultOccasionalLoudness;

    /// <summary>
    /// The integrated loudness, in LUFS, every occasional sound is levelled to, from the next one
    /// that starts after it is set.
    /// </summary>
    public double OccasionalLoudness => Volatile.Read(ref _occasionalLoudness);

    /// <summary>Whether <paramref name="loudness"/> is one the occasional sound's may be set to.</summary>
    public static bool IsOccasionalLoudness(double loudness) =>
        loudness >= QuietestOccasionalLoudness && loudness <= LoudestOccasionalLoudness;

    /// <summary>
    /// Reads the settings the file keeps. The file is the data volume's, which the operator can
    /// write by hand: one that holds no JSON object, or a setting not of its form, is ignored with
    /// a warning, and the settings keep their defaults until they are set.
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

        if (settings[OccasionalLoudnessName] is not { } loudness)
            return;

        if (
            loudness.GetValueKind() != JsonValueKind.Number
            || !IsOccasionalLoudness(loudness.GetValue<double>())
        )
        {
            Logger.Warning(
                "Ignoring the occasional loudness {Loudness} in the settings file {Path}, which is not a loudness from {Quietest} to {Loudest} LUFS",
                loudness.ToJsonString(),
                _path,
                QuietestOccasionalLoudness,
                LoudestOccasionalLoudness
            );
            return;
        }

        Volatile.Write(ref _occasionalLoudness, loudness.GetValue<double>());
        Logger.Information("The occasional sound's loudness is {Loudness} LUFS, as {Path} keeps it", OccasionalLoudness, _path);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// Sets the occasional sound's loudness, one <see cref="IsOccasionalLoudness"/> allows, and
    /// keeps it in the file. The file is written whole, to a temporary file renamed over it, so a
    /// write the process does not finish leaves the one before.
    /// </summary>
    public async Task SetOccasionalLoudnessAsync(double loudness, CancellationToken cancellationToken)
    {
        if (!IsOccasionalLoudness(loudness))
            throw new ArgumentOutOfRangeException(nameof(loudness), loudness, null);

        await _lock.WaitAsync(cancellationToken);
        try
        {
            var directory = Path.GetDirectoryName(_path)!;
            Directory.CreateDirectory(directory);
            var temporary = Path.Combine(directory, $".settings.{Guid.NewGuid():N}.tmp");
            try
            {
                await File.WriteAllTextAsync(temporary, Settings(loudness).ToJsonString(), cancellationToken);
                File.Move(temporary, _path, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }

            Volatile.Write(ref _occasionalLoudness, loudness);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>The settings as the server publishes them on <see cref="StateTopic"/>.</summary>
    public string State() => Settings(OccasionalLoudness).ToJsonString();

    private static JsonObject Settings(double occasionalLoudness) => new() { [OccasionalLoudnessName] = occasionalLoudness };
}
