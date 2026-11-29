using System.Text.Json;
using System.Text.Json.Serialization;
using IntercomServer.Utils.Audio.Calibration;

namespace IntercomTestWeb.Services;

// How a Calibrate result goes on the wire: ResonanceResult as it is, snake_case as IntercomJson
// writes it, but with every field present. A null (frequency_hz and error, failure on success) is
// written, not left out, and a number that is not finite, which System.Text.Json refuses to write,
// goes out as null, so a NaN in the analysis cannot drop the event. Its enum goes out snake_case.
public static class CalibrationJson
{
    public static readonly JsonSerializerOptions ResultOptions = new(IntercomJson.Options)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Converters =
        {
            new FiniteDoubleConverter(),
            new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower),
        },
    };

    // The run's files: the result and the status as the browser gets them, indented.
    public static readonly JsonSerializerOptions FileOptions = new(ResultOptions) { WriteIndented = true };
}

public sealed class ResonanceResultJsonConverter : JsonConverter<ResonanceResult>
{
    public override ResonanceResult? Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options
    ) => JsonSerializer.Deserialize<ResonanceResult>(ref reader, CalibrationJson.ResultOptions);

    public override void Write(
        Utf8JsonWriter writer,
        ResonanceResult value,
        JsonSerializerOptions options
    ) => JsonSerializer.Serialize(writer, value, CalibrationJson.ResultOptions);
}

public sealed class FiniteDoubleConverter : JsonConverter<double>
{
    public override double Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options
    ) => reader.TokenType == JsonTokenType.Null ? double.NaN : reader.GetDouble();

    public override void Write(Utf8JsonWriter writer, double value, JsonSerializerOptions options)
    {
        if (double.IsFinite(value))
            writer.WriteNumberValue(value);
        else
            writer.WriteNullValue();
    }

    public override bool HandleNull => true;
}
