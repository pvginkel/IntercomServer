using IntercomServer.Utils.Audio;

namespace IntercomServer.Utils;

/// <param name="Capabilities">
/// What the device says it can do, such as <c>intercom</c> and <c>pa</c>, or null for firmware
/// that publishes no <c>capabilities</c>.
/// </param>
public record DeviceConfiguration(
    string? UniqueId,
    DeviceAudioFormats? AudioFormats,
    DeviceDeviceConfiguration? Device,
    string? Endpoint,
    IReadOnlyList<string>? Capabilities
);

public record DeviceAudioFormats(DeviceAudioFormat? In, DeviceAudioFormat? Out);

public record DeviceAudioFormat(string? ChannelLayout, int? SampleRate, int? BitRate)
{
    public static DeviceAudioFormat FromAudioFormat(AudioFormat audioFormat)
    {
        return new DeviceAudioFormat(
            audioFormat.ChannelLayout.ToString().ToLower(),
            audioFormat.SampleRate,
            audioFormat.BitRate
        );
    }
}

public record DeviceDeviceConfiguration(
    string? Manufacturer,
    string? Model,
    string? Name,
    string? FirmwareVersion
);
