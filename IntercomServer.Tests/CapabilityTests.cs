using IntercomServer.Tests.Harness;
using static IntercomServer.Tests.Harness.Commands;

namespace IntercomServer.Tests;

/// <summary>
/// A device that lists <c>capabilities</c> in its configuration is what they say, whatever
/// microphone it advertises. One that lists <c>intercom</c> is rung by a call request while it is
/// online and enabled, and its click and long click act, enabled or not. One whose list lacks it,
/// an empty list and one of values the server does not know included, is never rung, and its
/// click and long click place, join, accept and reject no call and start no conversation. A
/// device that publishes none is an intercom while it has a microphone (<c>MicrophoneTests</c>);
/// whom the doorbell reaches is <c>DoorbellTests</c>'. The line the server logs for a
/// configuration names the capabilities it read, or that the device publishes none.
/// </summary>
public sealed class CapabilityTests
{
    // A fifth of a second of a sound, one packet each 20 ms.
    private const int Packets = 10;

    [Fact]
    public async Task A_call_request_rings_each_online_enabled_device_that_lists_intercom_whatever_its_microphone_and_none_whose_list_lacks_it()
    {
        await using var harness = await ServerHarness.StartAsync();
        var caller = await AddListingAsync(harness, "0x0a0001", "intercom", "pa");
        var intercom = await AddListingAsync(harness, "0x0a0002", "intercom", "pa");
        var withoutMicrophone = await harness.AddDeviceAsync("0x0a0003");
        await withoutMicrophone.PublishConfigurationAsync(
            TestDevice.WithCapabilities(withoutMicrophone.ConfigurationWithoutMicrophone(), "intercom")
        );
        await withoutMicrophone.PublishStateAsync();
        var withoutCapabilities = await harness.AddDeviceAsync("0x0a0004");
        await withoutCapabilities.ComeOnlineAsync();
        var disabled = await harness.AddDeviceAsync("0x0a0005");
        await disabled.PublishConfigurationAsync(disabled.ConfigurationWithCapabilities("intercom", "pa"));
        await disabled.PublishStateAsync(enabled: false);
        var pa = await AddListingAsync(harness, "0x0a0006", "pa");
        var empty = await AddListingAsync(harness, "0x0a0007");
        var unknown = await AddListingAsync(harness, "0x0a0008", "speaker");

        await Calls.RequestAsync(caller, intercom, withoutMicrophone, withoutCapabilities);

        var ring = await intercom.NextPacketsAsync(Packets);
        Assert.True(AudioPacket.SameAudio(ring, await withoutMicrophone.NextPacketsAsync(Packets)));
        Assert.True(AudioPacket.SameAudio(ring, await withoutCapabilities.NextPacketsAsync(Packets)));
        foreach (var passedOver in new[] { disabled, pa, empty, unknown })
        {
            Assert.True(passedOver.ReceivedPacketCount == 0, $"Device {passedOver.DeviceId} was rung.");
            await harness.AssertSentNoCommandAsync(passedOver);
        }
    }

    [Fact]
    public async Task The_click_and_long_click_of_a_device_that_lists_intercom_act_enabled_or_not_and_whatever_its_microphone()
    {
        await using var harness = await ServerHarness.StartAsync();
        var disabled = await harness.AddDeviceAsync("0x0a0001");
        await disabled.PublishConfigurationAsync(disabled.ConfigurationWithCapabilities("intercom", "pa"));
        await disabled.PublishStateAsync(enabled: false);
        var withoutMicrophone = await harness.AddDeviceAsync("0x0a0002");
        await withoutMicrophone.PublishConfigurationAsync(
            TestDevice.WithCapabilities(withoutMicrophone.ConfigurationWithoutMicrophone(), "intercom")
        );
        await withoutMicrophone.PublishStateAsync();
        var called = await AddListingAsync(harness, "0x0a0003", "intercom", "pa");

        // Each one's click places a call, which its second click cancels.
        foreach (var caller in new[] { disabled, withoutMicrophone })
        {
            var rung = caller == disabled ? new[] { withoutMicrophone, called } : [called];
            await Calls.RequestAsync(caller, rung);
            await caller.ClickAsync();
            await caller.ExpectCommandsAsync(RedLed(Led.Off));
            foreach (var device in rung)
                await device.ExpectCommandsAsync(RedLed(Led.Off));
        }

        // A long click starts a conversation, which is undone with ChatGPT off.
        await disabled.LongClickAsync();

        await disabled.ExpectCommandsAsync(
            AddEndpoint(harness.AudioEndpoint),
            GreenLed(Led.On),
            Recording(true),
            RemoveEndpoint(harness.AudioEndpoint),
            Recording(false),
            GreenLed(Led.Off)
        );
    }

    [Theory]
    [InlineData("")]
    [InlineData("pa")]
    [InlineData("speaker")]
    public async Task A_device_whose_list_lacks_intercom_neither_places_a_call_nor_starts_a_conversation_though_it_has_a_microphone(
        string capabilities
    )
    {
        await using var harness = await ServerHarness.StartAsync();
        var intercom = await AddListingAsync(harness, "0x0a0001", "intercom", "pa");
        var device = await AddListingAsync(
            harness,
            "0x0a0002",
            capabilities.Split(',', StringSplitOptions.RemoveEmptyEntries)
        );

        await device.ClickAsync();
        await device.LongClickAsync();

        // Had a click placed a call, the intercom's click would accept it, and were the device
        // rung, the intercom's click would ring it.
        await intercom.ClickAsync();

        await intercom.ExpectCommandsAsync(RedLed(Led.CallNotPossible));
        await harness.AssertSentNoCommandAsync(device);
    }

    [Fact]
    public async Task A_device_whose_list_lacks_intercom_neither_accepts_nor_rejects_a_ringing_call_nor_joins_it()
    {
        await using var harness = await ServerHarness.StartAsync();
        var caller = await AddListingAsync(harness, "0x0a0001", "intercom", "pa");
        var called = await AddListingAsync(harness, "0x0a0002", "intercom", "pa");
        var pa = await AddListingAsync(harness, "0x0a0003", "pa");
        await Calls.RequestAsync(caller, called);

        await pa.ClickAsync();
        await pa.LongClickAsync();

        // The call still rings: the called device's click accepts it. Had the click accepted it,
        // the caller would be sent the other's endpoint, and had the long click rejected it, the
        // caller's red LED would blink.
        await called.ClickAsync();
        await caller.ExpectCommandsAsync(
            RedLed(Led.Off),
            GreenLed(Led.On),
            Recording(true),
            AddEndpoint(called.Endpoint)
        );
        await called.ExpectCommandsAsync(
            RedLed(Led.Off),
            AddEndpoint(caller.Endpoint),
            GreenLed(Led.On),
            Recording(true)
        );

        await pa.ClickAsync();

        // Had it joined, the next command to each in the call would be its endpoint.
        await Calls.EndAsync(caller, caller, called);
        await harness.AssertSentNoCommandAsync(pa);
    }

    [Fact]
    public async Task The_configuration_line_names_the_capabilities_the_server_read_or_that_the_device_publishes_none_and_warns_of_neither()
    {
        using var log = ServerLog.Capture();
        await using var harness = await ServerHarness.StartAsync();
        var intercom = await harness.AddDeviceAsync("0x0a0001");
        var empty = await harness.AddDeviceAsync("0x0a0002");
        var withoutCapabilities = await harness.AddDeviceAsync("0x0a0003");
        var configuration = intercom.ConfigurationWithCapabilities("intercom", "pa");
        configuration["device"]!["name"] = "Keuken";
        await intercom.PublishConfigurationAsync(configuration);
        await empty.PublishConfigurationAsync(empty.ConfigurationWithCapabilities());
        configuration = withoutCapabilities.DefaultConfiguration();
        configuration["device"]!["name"] = "Intercom 2";
        await withoutCapabilities.PublishConfigurationAsync(configuration);

        var listed = await ConfigurationLineAsync(log, intercom);
        Assert.Contains("Name = Keuken", listed);
        Assert.EndsWith(""" capabilities ["intercom","pa"]""", listed);
        Assert.EndsWith(" capabilities []", await ConfigurationLineAsync(log, empty));
        var none = await ConfigurationLineAsync(log, withoutCapabilities);
        Assert.Contains("Name = Intercom 2", none);
        Assert.EndsWith(
            ", which publishes no capabilities, so its microphone decides its calls and the doorbell",
            none
        );
        Assert.Empty(log.Warnings());
    }

    // The line opens as it did before the server read capabilities, with the configuration whole.
    private static Task<string> ConfigurationLineAsync(ServerLog log, TestDevice device) =>
        log.LoggedAsync<Server>(
            message => message.StartsWith(
                $"Received configuration for device {device.DeviceId} configuration DeviceConfiguration {{ UniqueId = {device.DeviceId}, "
            ),
            $"the configuration of {device.DeviceId}"
        );

    // Connects a device that publishes the default configuration listing capabilities, and an
    // online, enabled state.
    private static async Task<TestDevice> AddListingAsync(
        ServerHarness harness,
        string deviceId,
        params string[] capabilities
    )
    {
        var device = await harness.AddDeviceAsync(deviceId);
        await device.PublishConfigurationAsync(device.ConfigurationWithCapabilities(capabilities));
        await device.PublishStateAsync();
        return device;
    }
}
