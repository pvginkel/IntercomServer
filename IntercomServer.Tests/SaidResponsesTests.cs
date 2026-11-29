using IntercomServer.ChatGpt;
using IntercomServer.Tests.Harness;

namespace IntercomServer.Tests;

/// <summary>
/// What the model said is logged one line per response, naming the device and the response's
/// times in the session. Live sends the model's speech as fragments, each with its times, and marks
/// no response's end, so the fragments with no gap between their times are one response, logged at
/// the next gap or once no fragment has come for the quiet, and the response under way is logged
/// when the conversation ends.
/// </summary>
public sealed class SaidResponsesTests
{
    private static readonly TimeSpan Gap = TimeSpan.FromSeconds(1);

    [Fact]
    public async Task Fragments_without_a_gap_are_one_line_with_their_times_logged_once_the_quiet_has_passed()
    {
        using var log = ServerLog.Capture();
        using var said = new SaidResponses("0x0a0001", Gap, TimeSpan.FromMilliseconds(200));

        said.Add(" Hoi,", 1400, 1700);
        said.Add(" waarmee kan ik", 1700, 2300);
        said.Add(" je helpen?", 2900, 3500);
        await log.LoggedAsync<SaidResponses>(
            "ChatGPT said to the user at 0x0a0001, 1400 to 3500 ms into the session: Hoi, waarmee kan ik je helpen?"
        );

        said.Add(" Het licht", 7200, 7600);
        said.Add(" is aan.", 7600, 8100);
        await log.LoggedAsync<SaidResponses>(
            "ChatGPT said to the user at 0x0a0001, 7200 to 8100 ms into the session: Het licht is aan."
        );

        Assert.Equal(2, log.Messages<SaidResponses>().Count);
    }

    [Fact]
    public void A_gap_in_the_model_s_speech_ends_a_response_however_fast_its_fragments_come()
    {
        using var log = ServerLog.Capture();
        var said = new SaidResponses("0x0a0001", Gap, TimeSpan.FromMinutes(1));

        said.Add(" Het is", 4000, 4400);
        said.Add(" kwart over drie.", 4400, 5300);
        said.Add(" Graag", 6300, 6600);
        said.Add(" gedaan!", 6600, 7000);

        Assert.Equal(
            new[] { "ChatGPT said to the user at 0x0a0001, 4000 to 5300 ms into the session: Het is kwart over drie." },
            log.Messages<SaidResponses>()
        );

        said.Dispose();

        Assert.Equal(
            new[]
            {
                "ChatGPT said to the user at 0x0a0001, 4000 to 5300 ms into the session: Het is kwart over drie.",
                "ChatGPT said to the user at 0x0a0001, 6300 to 7000 ms into the session: Graag gedaan!",
            },
            log.Messages<SaidResponses>()
        );
    }

    [Fact]
    public void The_response_under_way_is_logged_when_the_conversation_ends_and_nothing_after()
    {
        using var log = ServerLog.Capture();
        var said = new SaidResponses("0x0a0001", Gap, TimeSpan.FromMinutes(1));

        said.Add(" Tot", 9000, 9200);
        said.Add(" ziens.", 9200, 9600);
        said.Dispose();
        said.Add(" Nog iets.", 12000, 12500);
        said.Dispose();

        Assert.Equal(
            new[] { "ChatGPT said to the user at 0x0a0001, 9000 to 9600 ms into the session: Tot ziens." },
            log.Messages<SaidResponses>()
        );
    }

    [Fact]
    public void A_response_of_only_blanks_logs_nothing()
    {
        using var log = ServerLog.Capture();
        var said = new SaidResponses("0x0a0001", Gap, TimeSpan.FromMinutes(1));

        said.Add(" ", 1000, 1100);
        said.Dispose();

        Assert.Empty(log.Messages<SaidResponses>());
    }
}
