using System.Buffers.Binary;
using System.Net;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using IntercomServer.Utils;
using Serilog;

namespace IntercomServer.ChatGpt.Audio;

/// <summary>
/// A conversation's microphone: the datagrams a device sends the server's audio endpoint, on their
/// way to the model. It keeps them from the moment it is made, in the order the shared
/// <see cref="UdpAudioServer"/> raises them, until <see cref="ReadAllAsync"/> hands them on, so
/// what the device sends while the session starts waits for the session. Each datagram is the
/// device's 4-byte big-endian packet index and its mono 16-bit PCM. A packet whose index is
/// behind one already handed on came out of order and stays out of the model's input; the
/// indices a packet skips are counted as lost. What the model is handed of each packet comes
/// from the <see cref="MicrophoneGate"/>, at the microphone's own rate.
/// </summary>
internal sealed class Microphone
{
    private static readonly ILogger Logger = Log.ForContext<Microphone>();

    private readonly UdpAudioServer _server;
    private readonly IPEndPoint _device;
    private readonly string _deviceId;
    private readonly int _holdMs;
    private readonly MicrophoneGate _gate;
    private readonly Channel<byte[]> _datagrams = Channel.CreateUnbounded<byte[]>(
        new UnboundedChannelOptions { SingleReader = true }
    );
    private volatile bool _stopped;

    // Touched only by the reader of ReadAllAsync.
    private uint? _nextIndex;
    private int _lost;
    private int _late;
    private readonly List<double> _levels = [];

    /// <param name="device">The device's source endpoint, by which its datagrams are told apart.</param>
    /// <param name="sampleRate">The rate of the device's microphone.</param>
    public Microphone(
        UdpAudioServer server,
        IPEndPoint device,
        string deviceId,
        int sampleRate,
        ChatGptConfiguration configuration
    )
    {
        _server = server;
        _device = device;
        _deviceId = deviceId;
        _holdMs = configuration.MicGateHoldMs;
        _gate = new MicrophoneGate(
            sampleRate,
            configuration.MicGateThreshold,
            configuration.MicGateAttackMs,
            configuration.MicGateHoldMs,
            configuration.MicGatePrerollMs
        );

        _server.Data += OnData;
    }

    /// <summary>
    /// The device's packets, from the first one kept, each as the device sent it and what the model
    /// is handed of it: null for a packet that came out of order. It ends at <see cref="Stop"/>,
    /// after which it hands on nothing more.
    /// </summary>
    public async IAsyncEnumerable<MicrophonePacket> ReadAllAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        await foreach (var datagram in _datagrams.Reader.ReadAllAsync(cancellationToken))
        {
            if (_stopped)
                yield break;

            yield return Take(datagram);
        }
    }

    /// <summary>Stops keeping the device's datagrams and ends <see cref="ReadAllAsync"/> (idempotent).</summary>
    public void Stop()
    {
        _stopped = true;
        _server.Data -= OnData;
        _datagrams.Writer.TryComplete();
    }

    /// <summary>
    /// Logs the conversation's one line on the microphone: its packets, those lost and those out of
    /// order, and the RMS percentiles over its packets. It holds no audio. Called by the reader of
    /// <see cref="ReadAllAsync"/> once it ends.
    /// </summary>
    public void LogSummary()
    {
        if (_levels.Count == 0)
        {
            Logger.Information("The microphone of {Device} sent no packets in the conversation", _deviceId);
            return;
        }

        var sorted = _levels.Order().ToArray();
        Logger.Information(
            "The microphone of {Device} sent {Packets} packets in the conversation, {Lost} lost and {Late} out of order; their RMS was {RmsP10:F0} at the 10th percentile, {RmsMedian:F0} at the median, {RmsP90:F0} at the 90th and {RmsMax:F0} at most",
            _deviceId,
            sorted.Length,
            _lost,
            _late,
            Percentile(sorted, 10),
            Percentile(sorted, 50),
            Percentile(sorted, 90),
            sorted[^1]
        );
    }

    // Raised by the shared UdpAudioServer, one datagram at a time.
    private void OnData(object? sender, UdpAudioDataEventArgs e)
    {
        if (!e.RemoteEndpoint.Equals(_device) || e.Data.Length <= 4 || (e.Data.Length - 4) % 2 != 0)
            return;

        _datagrams.Writer.TryWrite(e.Data);
    }

    private MicrophonePacket Take(byte[] datagram)
    {
        var index = BinaryPrimitives.ReadUInt32BigEndian(datagram);
        var pcm = datagram.AsSpan(4);
        var received = pcm.ToArray();
        var rms = MicrophoneGate.Rms(pcm);
        _levels.Add(rms);

        // The device's counter runs on within a recording, and a conversation is one recording,
        // so an index behind the next one expected is a packet that came late.
        if (_nextIndex is { } expected)
        {
            var ahead = (int)(index - expected);
            if (ahead < 0)
            {
                _late++;
                return new MicrophonePacket(received, null);
            }

            _lost += ahead;
        }
        _nextIndex = index + 1;

        var wasOpen = _gate.IsOpen;
        var modelInput = _gate.Process(pcm);
        if (_gate.IsOpen && !wasOpen)
            Logger.Information(
                "Mic gate started accepting audio for {Device} (rms {Rms:F0}, threshold {Threshold:F0})",
                _deviceId,
                rms,
                _gate.Threshold
            );
        else if (wasOpen && !_gate.IsOpen)
            Logger.Information(
                "Mic gate stopped accepting audio for {Device} after {Hold} ms below the threshold",
                _deviceId,
                _holdMs
            );

        return new MicrophonePacket(received, modelInput);
    }

    // The nearest-rank percentile of ascending values.
    private static double Percentile(double[] sorted, int percentile) =>
        sorted[Math.Max(0, (int)Math.Ceiling(percentile / 100.0 * sorted.Length) - 1)];
}

/// <summary>
/// One packet of a device's microphone: its PCM as the device sent it, and what the model is
/// handed of it, as many bytes at the same rate, or null for a packet that came out of order.
/// </summary>
internal readonly record struct MicrophonePacket(byte[] Received, byte[]? ModelInput);
