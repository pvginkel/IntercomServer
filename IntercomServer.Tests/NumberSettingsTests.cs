using IntercomServer.Tests.Harness;

namespace IntercomServer.Tests;

/// <summary>
/// The server's number settings are read once, at the start, as numbers of the invariant culture: a
/// value that is not one, or a port outside 0 to 65535, stops the start with a message that names
/// the setting and quotes the value. The ChatGPT bridge's are in <see cref="ChatGptSettingsTests"/>,
/// the occasional player's in <see cref="OccasionalPlayerTests"/>.
/// </summary>
public sealed class NumberSettingsTests
{
    [Theory]
    [InlineData("TRACK_MAX_SECONDS", "15m")]
    [InlineData("TRACK_MAX_BYTES", "50MB")]
    [InlineData("AMBIENT_LOUDNESS_LUFS", "-20 LUFS")]
    [InlineData("AMBIENT_FADE_MS", "1.5")]
    [InlineData("AMBIENT_PREBUFFER_MS", "200ms")]
    [InlineData("AMBIENT_CAP_SECONDS", "an hour")]
    [InlineData("HTTP_PORT", "http")]
    [InlineData("HTTP_PORT", "65536")]
    [InlineData("MQTT_PORT", "1883x")]
    [InlineData("MQTT_PORT", "-1")]
    [InlineData("AUDIO_PORT", "5004.0")]
    [InlineData("AUDIO_PORT", "70000")]
    public async Task A_number_setting_not_of_its_form_stops_the_start_naming_it(string setting, string value)
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ServerHarness.StartAsync(new Dictionary<string, string?> { [setting] = value })
        );

        Assert.StartsWith($"{setting} ", error.Message);
        Assert.EndsWith($", not '{value}'.", error.Message);
    }
}
