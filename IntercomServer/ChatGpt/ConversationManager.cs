using System.Collections.Concurrent;
using IntercomServer.Utils;
using Serilog;

namespace IntercomServer.ChatGpt;

/// <summary>
/// Manages the set of concurrent ChatGPT conversations (one per device). Each device can
/// hold its own conversation independently; conversations are not exclusive with each
/// other or with calls. This class owns only the OpenAI bridge — device control (LEDs,
/// recording, audio endpoints) lives in <see cref="StateManager"/>.
/// </summary>
internal sealed class ConversationManager(
    ChatGptConfiguration configuration,
    McpToolRegistry mcp,
    MemoryStore memory,
    VoiceSetup voice,
    AudioSender audioSender,
    UdpAudioServer audioServer,
    ConversationCloser closer
)
{
    private static readonly ILogger Logger = Log.ForContext<ConversationManager>();

    private readonly ConcurrentDictionary<string, Conversation> _conversations = new();

    /// <summary>Raised after a conversation has fully ended (from any cause).</summary>
    public event EventHandler<Device>? SessionEnded;

    /// <summary>
    /// Opens a conversation with <paramref name="device"/>, its microphone taken in the device's
    /// input format and the replies sent in its output format. From here on the conversation keeps
    /// the device's microphone, so it is opened before the device is told to record, and
    /// <see cref="StartAsync"/> starts its session. Returns null when the feature is not
    /// configured, the device cannot be used, or it is already chatting.
    /// </summary>
    public Conversation? Open(Device device)
    {
        if (!configuration.IsEnabled)
        {
            Logger.Warning("ChatGPT conversation requested but no OpenAI API key is configured.");
            return null;
        }

        if (device.Configuration?.Endpoint == null)
        {
            Logger.Warning(
                "Cannot start ChatGPT conversation: device {Device} has no audio endpoint.",
                device.DeviceId
            );
            return null;
        }

        if (device.InputFormat is not { } inputFormat || device.OutputFormat is not { } outputFormat)
        {
            Logger.Warning(
                "Cannot start ChatGPT conversation: device {Device} advertises no audio formats the server can take and produce ({Formats}).",
                device.DeviceId,
                device.Configuration.AudioFormats
            );
            return null;
        }

        var conversation = new Conversation(
            device,
            inputFormat,
            outputFormat,
            configuration,
            mcp,
            memory,
            voice,
            audioSender,
            audioServer,
            OnConversationClosing
        );

        if (!_conversations.TryAdd(device.DeviceId, conversation))
        {
            Logger.Warning("Device {Device} is already in a ChatGPT conversation.", device.DeviceId);
            // The conversation already took its MCP lease in the constructor; dispose it to release.
            conversation.Dispose();
            return null;
        }

        return conversation;
    }

    /// <summary>
    /// Starts the session of a conversation <see cref="Open"/> returned. Returns false when it
    /// fails to start; the caller then hands it to <see cref="Discard"/>. A conversation that a
    /// hang-up ends while its session starts has started, as far as the caller goes: its end has
    /// already freed the device.
    /// </summary>
    public async Task<bool> StartAsync(Conversation conversation)
    {
        try
        {
            if (await conversation.StartAsync())
                Logger.Information("Started ChatGPT conversation with device {Device}", conversation.Device.DeviceId);
            else
                Logger.Information(
                    "The ChatGPT conversation with device {Device} was hung up while it started",
                    conversation.Device.DeviceId
                );
            return true;
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to start ChatGPT conversation with device {Device}", conversation.Device.DeviceId);
            return false;
        }
    }

    /// <summary>
    /// Tears down a conversation <see cref="Open"/> returned whose session did not start
    /// (idempotent). Returns whether it was still its device's conversation, compared by identity:
    /// it is not once a hang-up has ended it, and the device may have opened another since.
    /// </summary>
    public bool Discard(Conversation conversation)
    {
        // Conversation keeps object's Equals, so this removes the device's entry only when it is
        // this very conversation.
        var wasCurrent = _conversations.TryRemove(
            new KeyValuePair<string, Conversation>(conversation.Device.DeviceId, conversation)
        );
        conversation.Dispose();
        return wasCurrent;
    }

    /// <summary>Ends the conversation for a device, if any (idempotent).</summary>
    public Task EndAsync(Device device)
    {
        if (_conversations.TryGetValue(device.DeviceId, out var conversation))
            conversation.End();

        return Task.CompletedTask;
    }

    public bool IsChatting(Device device) => _conversations.ContainsKey(device.DeviceId);

    // Raised once a conversation's live phase ends (hang-up, end_conversation, error or disconnect).
    // The device is freed immediately via SessionEnded; the conversation itself is handed to the
    // closer, which has the backend run the close-out in the conversation's session and then
    // disposes it. The conversation keeps its MCP lease until that disposal, so MCP tools stay
    // callable during the close-out.
    private void OnConversationClosing(Conversation conversation)
    {
        _conversations.TryRemove(conversation.Device.DeviceId, out _);

        SessionEnded?.Invoke(this, conversation.Device);

        closer.Close(conversation);
    }
}
