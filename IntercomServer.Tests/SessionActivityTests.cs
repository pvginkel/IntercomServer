using IntercomServer.ChatGpt;

namespace IntercomServer.Tests;

/// <summary>
/// The close-out hands the backend its prompt, and later closes the session, only once the session
/// has settled: a whole pause with no fragment of the user's transcript and no response of the
/// backend starting or ending, and no work in hand, which is a response running, a turn whose calls
/// are still being answered, or a <c>response.create</c> whose response has not started. Live
/// transcribes the user's last words after the hang-up and refuses <c>response.create</c> while a
/// call is unanswered. These run the sequences of OpenAI's events that sessions gave; a session
/// itself needs OpenAI, which the suite does not cover.
/// </summary>
public sealed class SessionActivityTests
{
    [Fact]
    public void A_session_with_nothing_going_on_is_settled()
    {
        var activity = new SessionActivity();

        Assert.True(activity.SettledSince(activity.Mark));
    }

    [Fact]
    public void A_fragment_of_the_user_s_transcript_unsettles_the_pause_it_comes_in()
    {
        var activity = new SessionActivity();
        var mark = activity.Mark;

        activity.Heard();

        Assert.False(activity.SettledSince(mark));
        Assert.True(activity.SettledSince(activity.Mark));
    }

    [Fact]
    public void A_response_that_started_and_ended_within_the_pause_unsettles_it()
    {
        var activity = new SessionActivity();
        var mark = activity.Mark;

        activity.Created();
        Assert.False(activity.SettledSince(activity.Mark));
        activity.Completed(withCalls: false);

        Assert.False(activity.SettledSince(mark));
        Assert.True(activity.SettledSince(activity.Mark));
    }

    [Fact]
    public void A_turn_whose_calls_are_answered_holds_the_session_until_its_continuation_has_ended()
    {
        var activity = new SessionActivity();
        activity.Created();
        activity.Completed(withCalls: true);
        Assert.False(activity.SettledSince(activity.Mark));

        activity.Answered(continued: true);
        Assert.False(activity.SettledSince(activity.Mark));

        activity.Created();
        Assert.False(activity.SettledSince(activity.Mark));

        activity.Completed(withCalls: false);
        Assert.True(activity.SettledSince(activity.Mark));
    }

    [Fact]
    public void A_turn_end_conversation_stops_is_over_once_its_calls_are_answered()
    {
        var activity = new SessionActivity();
        activity.Created();
        activity.Completed(withCalls: true);

        activity.Answered(continued: false);

        Assert.True(activity.SettledSince(activity.Mark));
    }

    [Fact]
    public void The_close_out_s_request_holds_the_session_until_its_response_has_ended()
    {
        var activity = new SessionActivity();

        activity.Requested();
        Assert.False(activity.SettledSince(activity.Mark));

        activity.Created();
        activity.Completed(withCalls: false);
        Assert.True(activity.SettledSince(activity.Mark));
    }

    [Fact]
    public void A_delegation_of_the_voice_beside_another_response_holds_the_session_until_both_have_ended()
    {
        var activity = new SessionActivity();
        activity.Requested();
        activity.Created();
        activity.Created();

        activity.Completed(withCalls: false);
        Assert.False(activity.SettledSince(activity.Mark));

        activity.Completed(withCalls: false);
        Assert.True(activity.SettledSince(activity.Mark));
    }
}
