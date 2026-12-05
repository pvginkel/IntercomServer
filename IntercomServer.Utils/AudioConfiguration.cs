namespace IntercomServer.Utils;

public record AudioConfiguration(
    double VolumeScaleLow,
    double VolumeScaleHigh,
    bool EnableAudioProcessing,
    int AudioBufferMs,
    int MicrophoneGainBits,
    bool RecordingAutoVolumeEnabled,
    double RecordingSmoothingFactor,
    bool PlaybackAutoVolumeEnabled,
    double PlaybackTargetDb,
    // The player's notch on the case's resonance (firmware audio plan W11.3). Optional on the wire:
    // the firmware keeps its value for a field a push leaves out, and null is not written.
    double? PlaybackNotchHz = null,
    double? PlaybackNotchDb = null,
    double? PlaybackNotchQ = null
);
