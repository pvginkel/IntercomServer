using System.Text.Json.Nodes;
using IntercomServer.ChatGpt;
using IntercomServer.Tests.Harness;

namespace IntercomServer.Tests;

/// <summary>
/// A voice described in the file <c>CHATGPT_VOICE_FILE</c> names is the server's to create in the
/// OpenAI account of its key: at its start it looks the voice up, by its name and a fingerprint of
/// its description, and creates it when the account does not have it, so a restart creates nothing
/// and a changed description is a new voice. The conversations speak with it by its id. A
/// conversation that starts while OpenAI creates the voice waits for it, within the start's time
/// limit, and the creation runs on past that. A refused creation fails the conversation, which does
/// not speak with another voice in its place, and the next one tries again. A file that is not a
/// description stops the start. These run against a stand-in for the account
/// (<see cref="FakeVoices"/>).
/// </summary>
public sealed class VoiceSetupTests
{
    private const string Dutch = """
        { "name": "Nederlands", "prompt": "Een Nederlandse vrouw.", "script_hint": "Goedemiddag, waar kan ik je mee helpen?" }
        """;

    private static readonly string DutchName = VoiceDescription.Parse(Dutch).AccountName;

    [Fact]
    public async Task A_voice_the_account_does_not_have_is_created_at_the_start_and_spoken_with()
    {
        using var log = ServerLog.Capture();
        await using var chatGpt = await ChatGptOn.StartAsync(voiceFile: Dutch);
        await log.LoggedAsync<VoiceSetup>($"ChatGPT speaks with the voice {DutchName}, voice_1, just created.");

        var request = Assert.Single(chatGpt.Live.Voices.Requests);
        Assert.True(
            JsonNode.DeepEquals(
                new JsonObject
                {
                    ["type"] = "prompt",
                    ["model"] = "auto",
                    ["name"] = DutchName,
                    ["prompt"] = "Een Nederlandse vrouw.",
                    ["script_hint"] = "Goedemiddag, waar kan ik je mee helpen?",
                },
                request
            ),
            request.ToJsonString()
        );
        Assert.Equal("""{"id":"voice_1"}""", await NextVoiceAsync(chatGpt, await OnlineAsync(chatGpt)));
    }

    [Fact]
    public async Task A_voice_the_account_has_is_spoken_with_and_none_is_created()
    {
        var id = "";
        await using var chatGpt = await ChatGptOn.StartAsync(
            voiceFile: Dutch,
            prepare: live =>
            {
                // The voice is on the second page, behind one of an earlier description.
                live.Voices.Add("Nederlands 00000000");
                live.Voices.Add("Support assistant");
                id = live.Voices.Add(DutchName);
            }
        );

        Assert.Equal($$"""{"id":"{{id}}"}""", await NextVoiceAsync(chatGpt, await OnlineAsync(chatGpt)));
        Assert.Empty(chatGpt.Live.Voices.Requests);
    }

    [Theory]
    [InlineData("Een Nederlandse man.", "Goedemiddag, waar kan ik je mee helpen?")]
    [InlineData("Een Nederlandse vrouw.", "Goedemorgen, waar kan ik je mee helpen?")]
    public void A_changed_description_is_a_voice_of_its_own(string prompt, string scriptHint)
    {
        var changed = new VoiceDescription("Nederlands", prompt, scriptHint);

        Assert.StartsWith("Nederlands ", changed.AccountName);
        Assert.NotEqual(DutchName, changed.AccountName);
    }

    [Fact]
    public async Task With_no_description_the_voice_is_the_one_named_and_the_account_is_left_alone()
    {
        using var log = ServerLog.Capture();
        await using var chatGpt = await ChatGptOn.StartAsync();

        Assert.Equal("\"marin\"", await NextVoiceAsync(chatGpt, await OnlineAsync(chatGpt)));
        Assert.Empty(log.Messages<VoiceSetup>());
    }

    [Fact]
    public async Task A_creation_that_outlasts_a_start_s_time_limit_fails_that_conversation_and_serves_the_next()
    {
        using var log = ServerLog.Capture();
        await using var chatGpt = await ChatGptOn.StartAsync(
            startTimeoutSeconds: 1,
            voiceFile: Dutch,
            prepare: live => live.Voices.Hold()
        );
        var device = await OnlineAsync(chatGpt);

        await device.LongClickAsync();
        await device.ExpectCommandsAsync([.. ChatGptOn.Opened(chatGpt.Harness), .. ChatGptOn.Reset(chatGpt.Harness)]);

        chatGpt.Live.Voices.Release();
        await log.LoggedAsync<VoiceSetup>($"ChatGPT speaks with the voice {DutchName}, voice_1, just created.");
        Assert.Equal("""{"id":"voice_1"}""", await NextVoiceAsync(chatGpt, device));
        Assert.Single(chatGpt.Live.Voices.Requests);
    }

    [Fact]
    public async Task A_refused_creation_is_logged_and_the_next_conversation_tries_again()
    {
        using var log = ServerLog.Capture();
        await using var chatGpt = await ChatGptOn.StartAsync(
            voiceFile: Dutch,
            prepare: live => live.Voices.RefuseNext()
        );
        await log.LoggedAsync<VoiceSetup>(
            $"Could not set up the voice {DutchName}; the next conversation tries again."
        );

        Assert.Equal("""{"id":"voice_1"}""", await NextVoiceAsync(chatGpt, await OnlineAsync(chatGpt)));
        Assert.Equal(2, chatGpt.Live.Voices.Requests.Count);
    }

    [Theory]
    [InlineData("Een Nederlandse vrouw.")]
    [InlineData("null")]
    [InlineData("""{ "name": "Nederlands", "prompt": "Een Nederlandse vrouw." }""")]
    [InlineData("""{ "name": "Nederlands", "prompt": " ", "script_hint": "Goedemiddag." }""")]
    [InlineData("""{ "name": "Nederlands", "prompt": "Een vrouw.", "script_hint": "Goedemiddag.", "accent": "nl" }""")]
    public async Task A_file_that_is_not_a_description_stops_the_start_naming_the_setting(string voiceFile)
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ChatGptOn.StartAsync(voiceFile: voiceFile)
        );

        Assert.StartsWith("CHATGPT_VOICE_FILE ", error.Message);
    }

    [Fact]
    public async Task A_file_that_is_not_there_stops_the_start_naming_the_setting()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ServerHarness.StartAsync(
                new Dictionary<string, string?>
                {
                    ["CHATGPT_VOICE_FILE"] = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.json"),
                }
            )
        );

        Assert.StartsWith("CHATGPT_VOICE_FILE ", error.Message);
    }

    private static async Task<TestDevice> OnlineAsync(ChatGptOn chatGpt)
    {
        var device = await chatGpt.Harness.AddDeviceAsync("0x0a0001");
        await device.ComeOnlineAsync();
        return device;
    }

    // Starts a conversation on the device and returns the voice its session start asks for.
    private static async Task<string> NextVoiceAsync(ChatGptOn chatGpt, TestDevice device)
    {
        await device.LongClickAsync();
        await device.ExpectCommandsAsync(ChatGptOn.Opened(chatGpt.Harness));
        var start = await chatGpt.Live.NextStartAsync();
        return JsonNode.Parse(start.Message)!["session"]!["audio"]!["output"]!["voice"]!.ToJsonString();
    }
}
