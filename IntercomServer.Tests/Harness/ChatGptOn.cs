using System.Globalization;
using static IntercomServer.Tests.Harness.Commands;

namespace IntercomServer.Tests.Harness;

/// <summary>
/// The server with ChatGPT on, its OpenAI the stand-in: the key never leaves the test process. A
/// start's time limit outlasts the test unless the test sets one.
/// </summary>
internal sealed class ChatGptOn : IAsyncDisposable
{
    private readonly string _directory;

    private ChatGptOn(FakeLive live, ServerHarness harness, string directory)
    {
        Live = live;
        Harness = harness;
        _directory = directory;
    }

    public FakeLive Live { get; }

    public ServerHarness Harness { get; }

    /// <param name="startTimeoutSeconds">The time limit on a session's start.</param>
    /// <param name="voiceFile">What the file <c>CHATGPT_VOICE_FILE</c> names holds; null leaves the setting out.</param>
    /// <param name="prepare">Sets the stand-in up before the server starts.</param>
    public static async Task<ChatGptOn> StartAsync(
        int startTimeoutSeconds = 120,
        string? voiceFile = null,
        Action<FakeLive>? prepare = null
    )
    {
        var directory = Directory.CreateTempSubdirectory("intercom-server-tests-").FullName;
        FakeLive? live = null;
        try
        {
            var closeOutPrompt = Path.Combine(directory, "close-out.md");
            await File.WriteAllTextAsync(closeOutPrompt, "Close out.", TestContext.Current.CancellationToken);

            live = await FakeLive.StartAsync();
            prepare?.Invoke(live);
            var settings = new Dictionary<string, string?>
            {
                ["OPENAI_API_KEY"] = FakeLive.ApiKey,
                ["CHATGPT_CLOSE_OUT_PROMPT_FILE"] = closeOutPrompt,
                ["CHATGPT_LIVE_URL"] = live.Url,
                ["CHATGPT_VOICES_URL"] = live.VoicesUrl,
                ["CHATGPT_START_TIMEOUT_SECONDS"] = startTimeoutSeconds.ToString(CultureInfo.InvariantCulture),
                // No MCP servers: the file is not there.
                ["MCP_CONFIG_FILE"] = Path.Combine(directory, "mcpservers.json"),
            };
            if (voiceFile != null)
            {
                settings["CHATGPT_VOICE_FILE"] = Path.Combine(directory, "voice.json");
                await File.WriteAllTextAsync(
                    settings["CHATGPT_VOICE_FILE"]!,
                    voiceFile,
                    TestContext.Current.CancellationToken
                );
            }

            return new ChatGptOn(live, await ServerHarness.StartAsync(settings), directory);
        }
        catch
        {
            if (live != null)
                await live.DisposeAsync();
            Directory.Delete(directory, recursive: true);
            throw;
        }
    }

    /// <summary>What a long click sends a device whose conversation opens.</summary>
    public static ExpectedCommand[] Opened(ServerHarness harness) =>
        [AddEndpoint(harness.AudioEndpoint), GreenLed(Led.On), Recording(true)];

    /// <summary>What a device is sent when its conversation ends or its start fails.</summary>
    public static ExpectedCommand[] Reset(ServerHarness harness) =>
        [RemoveEndpoint(harness.AudioEndpoint), Recording(false), GreenLed(Led.Off)];

    public async ValueTask DisposeAsync()
    {
        await Harness.DisposeAsync();
        await Live.DisposeAsync();
        Directory.Delete(_directory, recursive: true);
    }
}
