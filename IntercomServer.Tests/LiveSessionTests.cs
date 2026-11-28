using System.Text;
using System.Text.Json.Nodes;
using IntercomServer.ChatGpt;

namespace IntercomServer.Tests;

/// <summary>
/// The bridge's client of OpenAI's Live API starts a session with what Live fixes at its start:
/// the model, the voice model's instructions, one PCM rate for both directions, the voice, the
/// backend model of Responses delegation, and a developer message that asks for the greeting. An
/// intercom's 16 kHz microphone sets a 16 kHz session, so it goes in unresampled. OpenAI's events
/// are read as the bridge acts on them. These pin the events' shapes as OpenAI's reference gives
/// them; a session itself needs OpenAI, which the suite does not cover.
/// </summary>
public sealed class LiveSessionTests
{
    [Fact]
    public void A_session_starts_with_the_model_its_instructions_one_rate_the_voice_the_backend_and_the_greeting()
    {
        var start = LiveSession.StartMessage(
            new LiveSessionOptions("gpt-live-1.1", "Antwoord in het Nederlands.", 16000, "marin", "gpt-6-luna", "Greet them.")
        );

        Assert.True(
            JsonNode.DeepEquals(
                JsonNode.Parse(
                    """
                    {
                      "type": "session.start",
                      "session": {
                        "model": "gpt-live-1.1",
                        "instructions": "Antwoord in het Nederlands.",
                        "audio": { "format": { "type": "audio/pcm", "rate": 16000 }, "output": { "voice": "marin" } },
                        "delegation": { "type": "responses", "responses": { "model": "gpt-6-luna" } },
                        "input": [
                          { "type": "message", "role": "developer", "content": [{ "type": "input_text", "text": "Greet them." }] }
                        ]
                      }
                    }
                    """
                ),
                start
            ),
            start.ToJsonString()
        );
    }

    [Theory]
    [InlineData(16000, 16000)]
    [InlineData(24000, 24000)]
    [InlineData(8000, 16000)]
    [InlineData(22050, 24000)]
    [InlineData(48000, 24000)]
    public void A_microphone_at_a_rate_Live_takes_sets_the_session_s_rate_and_any_other_goes_to_one_it_takes(
        int microphoneRate,
        int sessionRate
    )
    {
        Assert.Equal(sessionRate, LiveSession.RateFor(microphoneRate));
    }

    [Fact]
    public void OpenAI_s_events_are_read_as_the_bridge_acts_on_them()
    {
        Assert.Equal(
            new LiveStarted("live_1", "gpt-live-1.1"),
            Parse("""{"type":"session.started","session":{"id":"live_1","model":"gpt-live-1.1","status":"active"}}""")
        );
        Assert.Equal(
            [1, 2, 3, 4],
            Assert.IsType<LiveOutputAudio>(Parse("""{"type":"session.output_audio.delta","delta":"AQIDBA=="}""")).Pcm
        );
        Assert.Equal(
            new LiveInputTranscript(" Hallo", 6800, 7000),
            Parse("""{"event_id":"e","type":"session.input_transcript.delta","delta":" Hallo","start_ms":6800,"end_ms":7000}""")
        );
        Assert.Equal(
            new LiveError("immutable_field_update", "The model cannot change."),
            Parse("""{"type":"error","error":{"type":"invalid_request_error","code":"immutable_field_update","message":"The model cannot change."}}""")
        );
        Assert.Equal(
            new LiveClosed("close_requested"),
            Parse("""{"type":"session.closed","reason":"close_requested","usage":{"seconds":14}}""")
        );
        Assert.Equal(
            "session.usage.updated",
            Assert.IsType<LiveOther>(Parse("""{"type":"session.usage.updated","usage":{"seconds":14}}""")).Type
        );
    }

    private static LiveEvent Parse(string json) => LiveSession.Parse(Encoding.UTF8.GetBytes(json));
}
