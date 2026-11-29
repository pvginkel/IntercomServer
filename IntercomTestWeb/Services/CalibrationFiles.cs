using System.Text.Json;
using IntercomServer.Utils.Audio.Calibration;
using Serilog;

namespace IntercomTestWeb.Services;

// What a Calibrate run leaves for debugging, in $DATA_DIR/calibrations/<UTC start>-<device id>/:
// recording.wav, the raw microphone as reassembled (gaps zero-filled); stream.wav, the sweeps as
// sent; result.json, the analysis; run.json, the run's last status with what it pushed and counted.
// Each is written as far as the run got. A file that cannot be written is logged, not a failure.
internal static class CalibrationFiles
{
    private static readonly ILogger Logger = Log.ForContext(typeof(CalibrationFiles));

    public static Task WriteAudioAsync(string directory, short[] recording, short[] stream, int sampleRate) =>
        Write(directory, "recording.wav and stream.wav", () =>
        {
            WriteWav(Path.Combine(directory, "recording.wav"), recording, sampleRate);
            WriteWav(Path.Combine(directory, "stream.wav"), stream, sampleRate);
            return Task.CompletedTask;
        });

    public static Task WriteResultAsync(string directory, ResonanceResult result) =>
        Write(directory, "result.json", () => WriteJson(Path.Combine(directory, "result.json"), result));

    public static Task WriteRunAsync(string directory, object run) =>
        Write(directory, "run.json", () => WriteJson(Path.Combine(directory, "run.json"), run));

    private static async Task Write(string directory, string what, Func<Task> write)
    {
        try
        {
            Directory.CreateDirectory(directory);
            await write();
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Could not write the Calibrate run's {What} to {Directory}", what, directory);
        }
    }

    private static async Task WriteJson<T>(string path, T value)
    {
        await using var file = File.Create(path);
        await JsonSerializer.SerializeAsync(file, value, CalibrationJson.FileOptions);
    }

    // 16-bit PCM mono.
    private static void WriteWav(string path, short[] samples, int sampleRate)
    {
        using var file = File.Create(path);
        using var writer = new BinaryWriter(file);
        var dataBytes = samples.Length * 2;

        writer.Write("RIFF"u8);
        writer.Write(36 + dataBytes);
        writer.Write("WAVE"u8);
        writer.Write("fmt "u8);
        writer.Write(16);
        writer.Write((short)1); // PCM
        writer.Write((short)1); // mono
        writer.Write(sampleRate);
        writer.Write(sampleRate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(dataBytes);
        foreach (var sample in samples)
            writer.Write(sample);
    }
}
