using IntercomServer.ChatGpt;
using IntercomServer.Tests.Harness;
using Microsoft.Extensions.DependencyInjection;

namespace IntercomServer.Tests;

/// <summary>
/// The ChatGPT bridge's number settings are read once, at the start, as numbers of the invariant
/// culture: a value that is not one stops the start, naming the setting, rather than running on the
/// default. The mic gate's times must not be negative, which a server with ChatGPT on checks at its
/// start, and the gate opens at an RMS of 500 held for 60 ms and closes after 500 ms below it by
/// default. The voice runs on gpt-live-1.1 and delegates to gpt-6-luna unless the settings name
/// other models.
/// The backend's prompt is read from its own file, and both prompts have their placeholders filled
/// in per conversation.
/// </summary>
public sealed class ChatGptSettingsTests
{
    [Fact]
    public async Task The_models_default_to_gpt_live_1_1_and_gpt_6_luna()
    {
        await using var harness = await ServerHarness.StartAsync();

        var configuration = harness.Services.GetRequiredService<ChatGptConfiguration>();

        Assert.Equal(("gpt-live-1.1", "gpt-6-luna"), (configuration.Model, configuration.BackendModel));
    }

    [Fact]
    public async Task The_models_are_read_as_set()
    {
        await using var harness = await ServerHarness.StartAsync(
            new Dictionary<string, string?>
            {
                ["CHATGPT_MODEL"] = "gpt-live-1",
                ["CHATGPT_BACKEND_MODEL"] = "gpt-6-sol",
            }
        );

        var configuration = harness.Services.GetRequiredService<ChatGptConfiguration>();

        Assert.Equal(("gpt-live-1", "gpt-6-sol"), (configuration.Model, configuration.BackendModel));
    }

    [Fact]
    public async Task The_backend_s_prompt_is_read_from_its_file_and_both_prompts_have_their_placeholders_filled_in()
    {
        var directory = Directory.CreateTempSubdirectory("intercom-server-tests-").FullName;
        try
        {
            var voicePrompt = Path.Combine(directory, "voice.md");
            var backendPrompt = Path.Combine(directory, "backend.md");
            await File.WriteAllTextAsync(voicePrompt, "Stem op {NOW} via {DEVICE_NAME}: {MEMORIES}", TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(backendPrompt, "Backend op {NOW} via {DEVICE_NAME}: {MEMORIES}", TestContext.Current.CancellationToken);

            await using var harness = await ServerHarness.StartAsync(
                new Dictionary<string, string?>
                {
                    ["CHATGPT_INSTRUCTIONS_FILE"] = voicePrompt,
                    ["CHATGPT_BACKEND_INSTRUCTIONS_FILE"] = backendPrompt,
                }
            );

            var options = Conversation.SessionOptions(
                harness.Services.GetRequiredService<ChatGptConfiguration>(),
                16000,
                new PromptValues("maandag 30 november", "Keuken", "- [Thee](thee.md)"),
                []
            );

            Assert.Equal(
                (
                    "Stem op maandag 30 november via Keuken: - [Thee](thee.md)",
                    "Backend op maandag 30 november via Keuken: - [Thee](thee.md)"
                ),
                (options.Instructions, options.BackendInstructions)
            );
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task The_number_settings_are_read_as_set()
    {
        await using var harness = await ServerHarness.StartAsync(
            new Dictionary<string, string?>
            {
                ["CHATGPT_CLOSE_OUT_TIMEOUT_SECONDS"] = "120",
                ["CHATGPT_MIC_GATE_THRESHOLD"] = "0.02",
                ["CHATGPT_MIC_GATE_ATTACK_MS"] = "70",
                ["CHATGPT_MIC_GATE_HOLD_MS"] = "700",
                ["CHATGPT_MIC_GATE_PREROLL_MS"] = "90",
            }
        );

        var configuration = harness.Services.GetRequiredService<ChatGptConfiguration>();

        Assert.Equal(
            (120, 0.02, 70, 700, 90),
            (
                configuration.CloseOutTimeoutSeconds,
                configuration.MicGateThreshold,
                configuration.MicGateAttackMs,
                configuration.MicGateHoldMs,
                configuration.MicGatePrerollMs
            )
        );
    }

    [Fact]
    public async Task The_gate_settings_have_their_defaults_when_unset()
    {
        await using var harness = await ServerHarness.StartAsync();

        var configuration = harness.Services.GetRequiredService<ChatGptConfiguration>();

        Assert.Equal(
            (500.0, 60, 500, 80),
            (
                configuration.MicGateThreshold,
                configuration.MicGateAttackMs,
                configuration.MicGateHoldMs,
                configuration.MicGatePrerollMs
            )
        );
    }

    [Theory]
    [InlineData("CHATGPT_MIC_GATE_ATTACK_MS")]
    [InlineData("CHATGPT_MIC_GATE_HOLD_MS")]
    [InlineData("CHATGPT_MIC_GATE_PREROLL_MS")]
    public async Task A_negative_gate_time_stops_the_start_of_a_server_with_chatgpt_on(string setting)
    {
        var closeOutPrompt = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(closeOutPrompt, "Close out.", TestContext.Current.CancellationToken);

            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ServerHarness.StartAsync(
                    new Dictionary<string, string?>
                    {
                        // ChatGPT on, with a key OpenAI never sees: the start stops first.
                        ["OPENAI_API_KEY"] = "sk-never-sent",
                        ["CHATGPT_CLOSE_OUT_PROMPT_FILE"] = closeOutPrompt,
                        [setting] = "-1",
                    }
                )
            );

            Assert.Equal($"{setting} must not be negative.", refused.Message);
        }
        finally
        {
            File.Delete(closeOutPrompt);
        }
    }

    [Theory]
    [InlineData("CHATGPT_CLOSE_OUT_TIMEOUT_SECONDS", "30s")]
    [InlineData("CHATGPT_MIC_GATE_THRESHOLD", "0,02")]
    [InlineData("CHATGPT_MIC_GATE_ATTACK_MS", "60.5")]
    [InlineData("CHATGPT_MIC_GATE_HOLD_MS", "four seconds")]
    [InlineData("CHATGPT_MIC_GATE_PREROLL_MS", "80ms")]
    public async Task A_number_setting_that_does_not_parse_stops_the_start_naming_it(string setting, string value)
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ServerHarness.StartAsync(new Dictionary<string, string?> { [setting] = value })
        );

        Assert.StartsWith($"{setting} ", error.Message);
    }
}
