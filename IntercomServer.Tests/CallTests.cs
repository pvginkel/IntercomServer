using IntercomServer.Tests.Harness;
using static IntercomServer.Tests.Harness.Commands;

namespace IntercomServer.Tests;

/// <summary>
/// A call, from its accept to its end. A click from any device but the caller accepts a ringing
/// call: the ring stops, and the caller and the device join the call. Joining one sends each
/// device in it the endpoint its new peer's configuration advertises, on <c>set/add_endpoint</c>,
/// and the joiner theirs, and turns the joiner's green LED and recording on. During a call, a
/// click from a device outside it joins it, and one from a device in it ends it for everyone,
/// each endpoint removed on <c>set/remove_endpoint</c>. A device that is removed from the server,
/// goes offline or reports ready after a reboot leaves the call, sent nothing itself: the others
/// drop its endpoint and talk on. Under auto-accept, a request puts every device it would ring
/// straight into the call.
/// </summary>
public sealed class CallTests
{
    // A fifth of a second of the ring, one packet each 20 ms.
    private const int Packets = 10;

    [Fact]
    public async Task A_rung_device_accepts_with_a_click_and_a_click_from_the_call_ends_it()
    {
        await using var harness = await ServerHarness.StartAsync();
        var caller = await harness.AddDeviceAsync("0x0a0001");
        var answerer = await harness.AddDeviceAsync("0x0a0002");
        var other = await harness.AddDeviceAsync("0x0a0003");
        await caller.ComeOnlineAsync();
        await answerer.ComeOnlineAsync();
        await other.ComeOnlineAsync();
        await Calls.RequestAsync(caller, answerer, other);
        await answerer.NextPacketsAsync(Packets);

        await answerer.ClickAsync();

        await caller.ExpectCommandsAsync(
            RedLed(Led.Off),
            GreenLed(Led.On),
            Recording(true),
            AddEndpoint(answerer.Endpoint)
        );
        await answerer.ExpectCommandsAsync(
            RedLed(Led.Off),
            AddEndpoint(caller.Endpoint),
            GreenLed(Led.On),
            Recording(true)
        );
        await other.ExpectCommandsAsync(RedLed(Led.Off));
        await Calls.AssertRingStoppedAsync(answerer, other);

        await caller.ClickAsync();

        await caller.ExpectCommandsAsync(
            GreenLed(Led.Off),
            Recording(false),
            RemoveEndpoint(answerer.Endpoint)
        );
        await answerer.ExpectCommandsAsync(
            GreenLed(Led.Off),
            Recording(false),
            RemoveEndpoint(caller.Endpoint)
        );
        await Calls.AssertNoCallAsync(other, caller, answerer);
    }

    [Fact]
    public async Task A_device_that_clicks_during_a_call_joins_it_and_the_end_reaches_all_three()
    {
        await using var harness = await ServerHarness.StartAsync();
        var caller = await harness.AddDeviceAsync("0x0a0001");
        var answerer = await harness.AddDeviceAsync("0x0a0002");
        var joiner = await harness.AddDeviceAsync("0x0a0003");
        await caller.ComeOnlineAsync();
        await answerer.ComeOnlineAsync();
        await joiner.ComeOnlineAsync();
        await Calls.StartAsync(caller, answerer, joiner);

        await joiner.ClickAsync();

        await caller.ExpectCommandsAsync(AddEndpoint(joiner.Endpoint));
        await answerer.ExpectCommandsAsync(AddEndpoint(joiner.Endpoint));
        await joiner.ExpectCommandsAsync(
            AddEndpoint(caller.Endpoint),
            AddEndpoint(answerer.Endpoint),
            GreenLed(Led.On),
            Recording(true)
        );

        await joiner.ClickAsync();

        await caller.ExpectCommandsAsync(
            GreenLed(Led.Off),
            Recording(false),
            RemoveEndpoint(answerer.Endpoint),
            RemoveEndpoint(joiner.Endpoint)
        );
        await answerer.ExpectCommandsAsync(
            GreenLed(Led.Off),
            Recording(false),
            RemoveEndpoint(caller.Endpoint),
            RemoveEndpoint(joiner.Endpoint)
        );
        await joiner.ExpectCommandsAsync(
            GreenLed(Led.Off),
            Recording(false),
            RemoveEndpoint(caller.Endpoint),
            RemoveEndpoint(answerer.Endpoint)
        );
        await Calls.AssertNoCallAsync(caller, answerer, joiner);
    }

    [Theory]
    [MemberData(nameof(Calls.Drops), MemberType = typeof(Calls))]
    public async Task A_device_removed_offline_or_rebooted_during_a_call_leaves_it_and_the_others_talk_on(
        string drop
    )
    {
        await using var harness = await ServerHarness.StartAsync();
        var caller = await harness.AddDeviceAsync("0x0a0001");
        var answerer = await harness.AddDeviceAsync("0x0a0002");
        var dropped = await harness.AddDeviceAsync("0x0a0003");
        await caller.ComeOnlineAsync();
        await answerer.ComeOnlineAsync();
        await dropped.ComeOnlineAsync();
        await Calls.StartAsync(caller, answerer, dropped);
        await Calls.JoinAsync(dropped, caller, answerer);

        await Calls.DropAsync(dropped, drop);

        // The others drop its endpoint, and the device itself is sent nothing.
        await caller.ExpectCommandsAsync(RemoveEndpoint(dropped.Endpoint));
        await answerer.ExpectCommandsAsync(RemoveEndpoint(dropped.Endpoint));

        // The call goes on between the other two, and ends without it; back, its click calls.
        await Calls.EndAsync(answerer, caller, answerer);
        await dropped.ComeOnlineAsync();
        await Calls.AssertNoCallAsync(dropped, caller, answerer);
    }

    // The click is published right behind the drop, so it reaches the server while the drop's
    // leave is still sending the others their endpoint removals: the server finishes the leave
    // first, and the click then ends the call for both.
    [Theory]
    [MemberData(nameof(Calls.Drops), MemberType = typeof(Calls))]
    public async Task A_click_right_behind_a_device_dropping_out_of_a_call_ends_it_for_the_others(
        string drop
    )
    {
        await using var harness = await ServerHarness.StartAsync();
        var caller = await harness.AddDeviceAsync("0x0a0001");
        var answerer = await harness.AddDeviceAsync("0x0a0002");
        var dropped = await harness.AddDeviceAsync("0x0a0003");
        await caller.ComeOnlineAsync();
        await answerer.ComeOnlineAsync();
        await dropped.ComeOnlineAsync();
        await Calls.StartAsync(caller, answerer, dropped);
        await Calls.JoinAsync(dropped, caller, answerer);

        await Calls.DropAsync(dropped, drop);
        await caller.ClickAsync();

        await caller.ExpectCommandsAsync(
            RemoveEndpoint(dropped.Endpoint),
            GreenLed(Led.Off),
            Recording(false),
            RemoveEndpoint(answerer.Endpoint)
        );
        await answerer.ExpectCommandsAsync(
            RemoveEndpoint(dropped.Endpoint),
            GreenLed(Led.Off),
            Recording(false),
            RemoveEndpoint(caller.Endpoint)
        );
        await dropped.ComeOnlineAsync();
        await Calls.AssertNoCallAsync(dropped, caller, answerer);
    }

    [Fact]
    public async Task Under_auto_accept_a_click_puts_every_other_online_enabled_device_straight_into_the_call()
    {
        await using var harness = await ServerHarness.StartAsync();
        var caller = await harness.AddDeviceAsync("0x0a0001");
        var first = await harness.AddDeviceAsync("0x0a0002");
        var second = await harness.AddDeviceAsync("0x0a0003");
        await caller.ComeOnlineAsync();
        await first.ComeOnlineAsync();
        await second.ComeOnlineAsync();
        await harness.PublishAsync("intercom/server/set/auto_accept", "true");

        await caller.ClickAsync();

        // Nothing blinks: the first device accepts at once, and the second joins.
        await caller.ExpectCommandsAsync(
            RedLed(Led.Off),
            GreenLed(Led.On),
            Recording(true),
            AddEndpoint(first.Endpoint),
            AddEndpoint(second.Endpoint)
        );
        await first.ExpectCommandsAsync(
            RedLed(Led.Off),
            AddEndpoint(caller.Endpoint),
            GreenLed(Led.On),
            Recording(true),
            AddEndpoint(second.Endpoint)
        );
        await second.ExpectCommandsAsync(
            RedLed(Led.Off),
            AddEndpoint(caller.Endpoint),
            AddEndpoint(first.Endpoint),
            GreenLed(Led.On),
            Recording(true)
        );

        await Calls.EndAsync(caller, caller, first, second);
    }

    [Fact]
    public async Task Auto_accept_set_back_to_false_rings_again()
    {
        await using var harness = await ServerHarness.StartAsync();
        var caller = await harness.AddDeviceAsync("0x0a0001");
        var called = await harness.AddDeviceAsync("0x0a0002");
        await caller.ComeOnlineAsync();
        await called.ComeOnlineAsync();

        await harness.PublishAsync("intercom/server/set/auto_accept", "true");
        await harness.PublishAsync("intercom/server/set/auto_accept", "false");

        await Calls.RequestAsync(caller, called);
    }
}
