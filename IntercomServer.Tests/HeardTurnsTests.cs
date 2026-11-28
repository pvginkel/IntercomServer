using IntercomServer.ChatGpt;
using IntercomServer.Tests.Harness;

namespace IntercomServer.Tests;

/// <summary>
/// What the model heard the user say is logged one line per turn, naming the device. Live sends
/// the user's speech as fragments and marks no turn's end, so the fragments that come without a
/// pause between them are one turn, logged once the pause has passed, and the turn under way is
/// logged when the conversation ends.
/// </summary>
public sealed class HeardTurnsTests
{
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(200);

    [Fact]
    public async Task Fragments_without_a_pause_are_one_line_logged_once_the_pause_has_passed()
    {
        using var log = ServerLog.Capture();
        using var heard = new HeardTurns("0x0a0001", Pause);

        heard.Add(" Hallo");
        heard.Add(", wat is de");
        heard.Add(" hoofdstad?");
        await log.LoggedAsync<HeardTurns>("ChatGPT heard the user at 0x0a0001 say: Hallo, wat is de hoofdstad?");

        heard.Add(" Dank");
        heard.Add(" je.");
        await log.LoggedAsync<HeardTurns>("ChatGPT heard the user at 0x0a0001 say: Dank je.");

        Assert.Equal(2, log.Messages<HeardTurns>().Count);
    }

    [Fact]
    public void The_turn_under_way_is_logged_when_the_conversation_ends_and_nothing_after()
    {
        using var log = ServerLog.Capture();
        var heard = new HeardTurns("0x0a0001", TimeSpan.FromMinutes(1));

        heard.Add(" Doe");
        heard.Add(" het licht aan.");
        heard.Dispose();
        heard.Add(" Nog iets.");
        heard.Dispose();

        Assert.Equal(
            new[] { "ChatGPT heard the user at 0x0a0001 say: Doe het licht aan." },
            log.Messages<HeardTurns>()
        );
    }

    [Fact]
    public void A_turn_of_only_blanks_logs_nothing()
    {
        using var log = ServerLog.Capture();
        var heard = new HeardTurns("0x0a0001", TimeSpan.FromMinutes(1));

        heard.Add(" ");
        heard.Dispose();

        Assert.Empty(log.Messages<HeardTurns>());
    }
}
