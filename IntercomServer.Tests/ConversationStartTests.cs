using IntercomServer.Tests.Harness;
using Microsoft.Extensions.DependencyInjection;
using static IntercomServer.Tests.Harness.Commands;

namespace IntercomServer.Tests;

/// <summary>
/// A long click with no call waiting or on starts a ChatGPT conversation: the server points the
/// device's microphone at its own audio endpoint and turns its green LED and recording on. With
/// ChatGPT off, as it is in the suite, the start fails, and the server takes all of that back.
/// During a call a long click does nothing. OpenAI's start of the session runs off the MQTT
/// handler, so every device's messages are handled while it runs: a click hangs up during it, and
/// another device's click places a call. A start OpenAI does not answer within
/// <c>CHATGPT_START_TIMEOUT_SECONDS</c> fails, and the device is reset; a start that fails once
/// the device has hung up and started another conversation leaves that one be. These run ChatGPT
/// against a stand-in for OpenAI's Live API that answers no start (<see cref="FakeLive"/>); a live
/// conversation needs OpenAI, which the suite does not cover.
/// </summary>
public sealed class ConversationStartTests
{
    [Fact]
    public async Task A_long_click_with_no_call_starts_a_conversation_which_is_undone_with_chatgpt_off()
    {
        await using var harness = await ServerHarness.StartAsync();
        var device = await harness.AddDeviceAsync("0x0a0001");
        var other = await harness.AddDeviceAsync("0x0a0002");
        await device.ComeOnlineAsync();
        await other.ComeOnlineAsync();

        await device.LongClickAsync();

        await device.ExpectCommandsAsync(
            AddEndpoint(harness.AudioEndpoint),
            GreenLed(Led.On),
            Recording(true),
            RemoveEndpoint(harness.AudioEndpoint),
            Recording(false),
            GreenLed(Led.Off)
        );

        // A device in a conversation is not rung: the other's call request rings this one.
        await Calls.AssertNoCallAsync(other, device);
    }

    [Fact]
    public async Task A_long_click_during_a_call_does_nothing()
    {
        await using var harness = await ServerHarness.StartAsync();
        var caller = await harness.AddDeviceAsync("0x0a0001");
        var answerer = await harness.AddDeviceAsync("0x0a0002");
        var outside = await harness.AddDeviceAsync("0x0a0003");
        await caller.ComeOnlineAsync();
        await answerer.ComeOnlineAsync();
        await outside.ComeOnlineAsync();
        await Calls.StartAsync(caller, answerer, outside);

        await caller.LongClickAsync();
        await outside.LongClickAsync();

        // The next command each one gets is the end's, then the next request's.
        await Calls.EndAsync(answerer, caller, answerer);
        await Calls.AssertNoCallAsync(outside, caller, answerer);
    }

    [Fact]
    public async Task Another_device_s_click_places_a_call_while_openai_starts_the_session()
    {
        await using var chatGpt = await ChatGptOn.StartAsync();
        var harness = chatGpt.Harness;
        var device = await harness.AddDeviceAsync("0x0a0001");
        var caller = await harness.AddDeviceAsync("0x0a0002");
        var rung = await harness.AddDeviceAsync("0x0a0003");
        await device.ComeOnlineAsync();
        await caller.ComeOnlineAsync();
        await rung.ComeOnlineAsync();

        await device.LongClickAsync();
        await device.ExpectCommandsAsync(ChatGptOn.Opened(harness));
        var start = await chatGpt.Live.NextStartAsync();
        Assert.Contains("\"session.start\"", start.Message);

        // The start hangs, and the caller's click rings the third device, not the one chatting.
        await Calls.RequestAsync(caller, rung);

        await device.ClickAsync();
        await device.ExpectCommandsAsync(ChatGptOn.Reset(harness));
    }

    [Fact]
    public async Task A_click_while_openai_starts_the_session_hangs_up_and_resets_the_device()
    {
        await using var chatGpt = await ChatGptOn.StartAsync();
        var harness = chatGpt.Harness;
        var device = await harness.AddDeviceAsync("0x0a0001");
        var other = await harness.AddDeviceAsync("0x0a0002");
        await device.ComeOnlineAsync();
        await other.ComeOnlineAsync();

        await device.LongClickAsync();
        await device.ExpectCommandsAsync(ChatGptOn.Opened(harness));
        var start = await chatGpt.Live.NextStartAsync();

        await device.ClickAsync();

        await device.ExpectCommandsAsync(ChatGptOn.Reset(harness));
        await start.ClosedAsync();
        // The device is free: its next click is a call request.
        await Calls.AssertNoCallAsync(device, other);
    }

    [Fact]
    public async Task A_start_openai_does_not_answer_in_time_fails_and_resets_the_device()
    {
        await using var chatGpt = await ChatGptOn.StartAsync(startTimeoutSeconds: 1);
        var harness = chatGpt.Harness;
        var device = await harness.AddDeviceAsync("0x0a0001");
        var other = await harness.AddDeviceAsync("0x0a0002");
        await device.ComeOnlineAsync();
        await other.ComeOnlineAsync();

        await device.LongClickAsync();
        await device.ExpectCommandsAsync(ChatGptOn.Opened(harness));
        var start = await chatGpt.Live.NextStartAsync();

        await device.ExpectCommandsAsync(ChatGptOn.Reset(harness));
        await start.ClosedAsync();
        await Calls.AssertNoCallAsync(device, other);
    }

    [Fact]
    public async Task A_start_that_fails_after_a_hang_up_and_a_new_long_click_leaves_the_new_conversation_be()
    {
        using var log = ServerLog.Capture();
        await using var chatGpt = await ChatGptOn.StartAsync();
        var harness = chatGpt.Harness;
        var device = await harness.AddDeviceAsync("0x0a0001");
        var other = await harness.AddDeviceAsync("0x0a0002");
        await device.ComeOnlineAsync();
        await other.ComeOnlineAsync();

        await device.LongClickAsync();
        await device.ExpectCommandsAsync(ChatGptOn.Opened(harness));
        var first = await chatGpt.Live.NextStartAsync();

        // The hang-up and the new long click land while the first start is pending, and the
        // first start fails before the server handles them: the test holds the lock the MQTT
        // handler takes, so the start's reset of the device waits behind the hang-up.
        var serverLock = harness.Services.GetRequiredService<ServerLock>();
        using (await serverLock.EnterAsync())
        {
            await device.ClickAsync();
            await device.LongClickAsync();
            await WaitUntilAsync(() => serverLock.Waiting == 1, "the server to take up the hang-up");

            await first.RefuseAsync();
            await log.LoggedAsync<IntercomServer.ChatGpt.ConversationManager>(
                $"Failed to start ChatGPT conversation with device {device.DeviceId}"
            );
            await WaitUntilAsync(() => serverLock.Waiting == 2, "the failed start to wait for the lock");
        }

        // The hang-up resets the device and the long click opens the second conversation; the
        // first start's failure sends the device nothing.
        await device.ExpectCommandsAsync([.. ChatGptOn.Reset(harness), .. ChatGptOn.Opened(harness)]);
        var second = await chatGpt.Live.NextStartAsync();

        // The second conversation is still on: a click hangs it up, and then the device is free.
        await device.ClickAsync();
        await device.ExpectCommandsAsync(ChatGptOn.Reset(harness));
        await second.ClosedAsync();
        await Calls.AssertNoCallAsync(device, other);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        using var timeout = new CancellationTokenSource(Timeouts.Observe);
        while (!condition())
        {
            if (timeout.IsCancellationRequested)
                throw new TimeoutException($"Waited {Timeouts.Observe.TotalSeconds:0} s for {what}.");

            await Task.Delay(TimeSpan.FromMilliseconds(10), TestContext.Current.CancellationToken);
        }
    }
}
